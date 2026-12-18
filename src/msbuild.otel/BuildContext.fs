namespace msbuild.otel

open System
open System.Collections.Generic
open System.Diagnostics

type BuildContext =
    { Parent: ActivityContext option
      IsCi: bool
      ResourceAttributes: KeyValuePair<string, obj> array }

module BuildContext =
    let private environmentValue name =
        Environment.GetEnvironmentVariable(name)
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)

    let private attributesFrom options =
        options
        |> List.choose id
        |> List.map (fun (name, value) -> KeyValuePair<string, obj>(name, box value))
        |> List.toArray

    let private addOption name = Option.map (fun value -> name, value)

    let private httpUrl =
        Option.filter (fun (value: string) ->
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))

    let private githubAttributes () =
        let runId =
            match environmentValue "GITHUB_RUN_ID", environmentValue "GITHUB_RUN_ATTEMPT" with
            | Some id, Some attempt -> Some $"{id}/{attempt}"
            | Some id, None -> Some id
            | None, _ -> None

        let repositoryUrl =
            match environmentValue "GITHUB_SERVER_URL", environmentValue "GITHUB_REPOSITORY" with
            | Some server, Some repository -> Some $"{server.TrimEnd('/')}/{repository}"
            | _ -> None

        let runUrl =
            match environmentValue "GITHUB_SERVER_URL",
                  environmentValue "GITHUB_REPOSITORY",
                  environmentValue "GITHUB_RUN_ID"
                with
            | Some server, Some repository, Some id -> Some $"{server.TrimEnd('/')}/{repository}/actions/runs/{id}"
            | _ -> None

        [ addOption "cicd.pipeline.action.name" (Some "BUILD")
          addOption "cicd.pipeline.name" (environmentValue "GITHUB_WORKFLOW")
          addOption "cicd.pipeline.run.id" runId
          addOption "cicd.pipeline.run.url.full" runUrl
          addOption "cicd.worker.id" (environmentValue "RUNNER_ID")
          addOption "cicd.worker.name" (environmentValue "RUNNER_NAME")
          addOption "vcs.repository.url.full" repositoryUrl
          addOption "vcs.ref.head.revision" (environmentValue "GITHUB_SHA")
          addOption "vcs.ref.head.name" (environmentValue "GITHUB_REF_NAME")
          addOption "vcs.ref.type" (environmentValue "GITHUB_REF_TYPE") ]

    let private azureAttributes () =
        let repositoryUrl =
            environmentValue "BUILD_REPOSITORY_URI"
            |> Option.map (fun value ->
                let value = value.TrimEnd('/')

                if value.EndsWith(".git", StringComparison.OrdinalIgnoreCase) then
                    value.Substring(0, value.Length - ".git".Length)
                else
                    value)

        let refAttributes =
            match environmentValue "BUILD_SOURCEBRANCH" with
            | Some value when value.StartsWith("refs/heads/", StringComparison.Ordinal) ->
                [ addOption "vcs.ref.head.name" (Some(value.Substring("refs/heads/".Length)))
                  addOption "vcs.ref.type" (Some "branch") ]
            | Some value when value.StartsWith("refs/tags/", StringComparison.Ordinal) ->
                [ addOption "vcs.ref.head.name" (Some(value.Substring("refs/tags/".Length)))
                  addOption "vcs.ref.type" (Some "tag") ]
            | _ -> [ None; None ]

        [ addOption "cicd.pipeline.action.name" (Some "BUILD")
          addOption "cicd.pipeline.name" (environmentValue "BUILD_DEFINITIONNAME")
          addOption "cicd.pipeline.run.id" (environmentValue "BUILD_BUILDID")
          addOption "cicd.pipeline.run.url.full" (environmentValue "BUILD_BUILDURI" |> httpUrl)
          addOption "cicd.worker.id" (environmentValue "AGENT_ID")
          addOption "cicd.worker.name" (environmentValue "AGENT_NAME")
          addOption "vcs.repository.url.full" repositoryUrl
          addOption "vcs.ref.head.revision" (environmentValue "BUILD_SOURCEVERSION")
          yield! refAttributes ]

    let fromEnvironment () =
        let traceparent =
            environmentValue "MSBUILD_OTEL_TRACEPARENT"
            |> Option.orElse (environmentValue "TRACEPARENT")

        let tracestate =
            environmentValue "MSBUILD_OTEL_TRACESTATE"
            |> Option.orElse (environmentValue "TRACESTATE")

        let mutable parentContext = Unchecked.defaultof<ActivityContext>

        let parent =
            match traceparent, tracestate with
            | None, Some _ -> Error "TRACESTATE requires a valid TRACEPARENT."
            | None, None -> Ok None
            | Some value, state when ActivityContext.TryParse(value, defaultArg state "", &parentContext) ->
                Ok(Some parentContext)
            | Some _, _ -> Error "TRACEPARENT is not a valid W3C traceparent."

        parent
        |> Result.map (fun parent ->
            let isGitHubActions = environmentValue "GITHUB_ACTIONS" = Some "true"

            let isAzurePipelines =
                environmentValue "TF_BUILD"
                |> Option.exists (fun value -> value.Equals("true", StringComparison.OrdinalIgnoreCase))

            let isCi =
                isGitHubActions
                || isAzurePipelines
                || (environmentValue "CI"
                    |> Option.exists (fun value -> value.Equals("true", StringComparison.OrdinalIgnoreCase)))

            let attributes =
                if isGitHubActions then
                    githubAttributes ()
                elif isAzurePipelines then
                    azureAttributes ()
                else
                    []

            { Parent = parent
              IsCi = isCi
              ResourceAttributes = attributesFrom attributes })
