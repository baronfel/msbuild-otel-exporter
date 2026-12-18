namespace msbuild.otel

open Microsoft.Build.Logging.StructuredLogger
open System
open System.Collections.Generic

module Ingest =
    open System.Diagnostics

    let read filePath = Serialization.Read filePath

    let analyze (b: Build) =
        BuildAnalyzer.AnalyzeBuild b
        b

    type NodeType =
        | Target
        | Import
        | NoImport
        | Task

    let inline startTime x =
        (^a: (member StartTime: System.DateTime) (x))

    let inline endTime x =
        (^a: (member EndTime: System.DateTime) (x))

    let inline column x = (^a: (member Column: System.Int32) (x))

    let inline addTimeBounds x (a: Activity) =
        a
            .SetStartTime((startTime x).ToUniversalTime())
            .SetEndTime((endTime x).ToUniversalTime())

    let start (a: Activity) = a.Start()

    let inline tag name (value: obj) (a: Activity) = a.AddTag(name, value)

    let rawFilePath p = tag "code.file.path" p

    let sourceFilePath (x: #IHasSourceFile) =
        if String.IsNullOrWhiteSpace x.SourceFilePath then
            id
        else
            rawFilePath x.SourceFilePath

    let lineNumber (x: #IHasLineNumber) = tag "code.line.number" x.LineNumber

    let inline columnNumber x a = tag "code.column.number" (column x) a

    let setType x =
        let value =
            match x with
            | Target -> "Target"
            | Import -> "Import"
            | NoImport -> "NoImport"
            | Task -> "Task"

        tag "msbuild.type" value

    let parseCondition (s: string) =
        if
            not (isNull s)
            && s.StartsWith("false condition; (", StringComparison.Ordinal)
        then
            let parensedCondition = s.Substring("false condition; (".Length)
            let separator = " was evaluated as "
            let n = parensedCondition.IndexOf(separator, StringComparison.Ordinal)
            let startPos = n + separator.Length

            if n < 0 || startPos + 2 >= parensedCondition.Length then
                parensedCondition, None
            else
                let condition = parensedCondition.Substring(0, n)

                let evaluated =
                    parensedCondition.Substring(startPos, parensedCondition.Length - startPos - 2)

                condition, Some evaluated
        else
            s, None

    let private MyActivitySource = new ActivitySource("msbuild")

    // StructuredLogger adds this code-less root error when a live build fails. It duplicates the real errors.
    let private isSyntheticBuildFailure (diagnostic: AbstractDiagnostic) =
        diagnostic :? Error
        && diagnostic.Parent :? Build
        && String.IsNullOrEmpty diagnostic.Code
        && String.IsNullOrEmpty diagnostic.File
        && diagnostic.Text = "Build failed."

    let private errorsIn (node: TreeNode) =
        let rec visit (current: TreeNode) =
            seq {
                for child in current.Children do
                    match child with
                    | :? Error as error when not (isSyntheticBuildFailure error) -> yield error
                    | :? TreeNode as child -> yield! visit child
                    | _ -> ()
            }

        visit node

    let private firstError node = errorsIn node |> Seq.tryHead

    let private warningsIn (node: TreeNode) =
        let rec visit (current: TreeNode) =
            seq {
                for child in current.Children do
                    match child with
                    | :? Warning as warning -> yield warning
                    | :? TreeNode as child -> yield! visit child
                    | _ -> ()
            }

        visit node

    let private isSpanNode (node: BaseNode) =
        match node with
        | :? Project
        | :? Target
        | :? Task
        | :? ProjectEvaluation -> true
        | _ -> false

    // Each diagnostic belongs to the closest exported span, so the walk stops at nodes that get their own spans.
    let private ownedDiagnostics (node: TreeNode) =
        let rec visit (current: TreeNode) =
            seq {
                for child in current.Children do
                    match child with
                    | :? AbstractDiagnostic as diagnostic when isSyntheticBuildFailure diagnostic -> ()
                    | :? AbstractDiagnostic as diagnostic -> yield diagnostic
                    | child when isSpanNode child -> ()
                    | :? TreeNode as child -> yield! visit child
                    | _ -> ()
            }

        visit node

    let private addDiagnosticEvents (node: TreeNode) (activity: Activity) =
        for diagnostic in ownedDiagnostics node do
            let name =
                match diagnostic with
                | :? Error -> "msbuild.error"
                | _ -> "msbuild.warning"

            let tags = ActivityTagsCollection()

            if not (String.IsNullOrEmpty diagnostic.Code) then
                tags.Add("msbuild.diagnostic.code", diagnostic.Code)

            if not (String.IsNullOrEmpty diagnostic.Text) then
                tags.Add("msbuild.diagnostic.message", diagnostic.Text)

            if not (String.IsNullOrEmpty diagnostic.File) then
                tags.Add("code.file.path", diagnostic.File)

            if diagnostic.LineNumber > 0 then
                tags.Add("code.line.number", diagnostic.LineNumber)

            if diagnostic.ColumnNumber > 0 then
                tags.Add("code.column.number", diagnostic.ColumnNumber)

            let timestamp =
                if diagnostic.Timestamp = DateTime.MinValue then
                    activity.StartTimeUtc
                else
                    diagnostic.Timestamp.ToUniversalTime()

            activity.AddEvent(ActivityEvent(name, DateTimeOffset(timestamp), tags))
            |> ignore

        activity

    // Only well-known global properties are exported because arbitrary /p: values can contain secrets.
    let private projectGlobalProperties =
        [ "Configuration", "msbuild.project.configuration"
          "Platform", "msbuild.project.platform"
          "TargetFramework", "msbuild.project.target_framework"
          "RuntimeIdentifier", "msbuild.project.runtime_identifier" ]

    let private addGlobalProperties (p: Project) (activity: Activity) =
        match p.GlobalProperties with
        | null -> ()
        | properties ->
            for propertyName, attributeName in projectGlobalProperties do
                properties
                |> Seq.tryFind (fun property ->
                    property.Key.Equals(propertyName, StringComparison.OrdinalIgnoreCase)
                    && not (String.IsNullOrEmpty property.Value))
                |> Option.iter (fun property ->
                    activity.AddTag(attributeName, property.Value)
                    |> ignore)

        activity

    let private markFailure scope (error: Error option) (activity: Activity) =
        let errorType, errorCode =
            error
            |> Option.bind (fun error -> Option.ofObj error.Code)
            |> function
                | Some code -> code, Some code
                | None -> $"msbuild.{scope}_failed", None

        activity.AddTag("error.type", errorType) |> ignore

        errorCode
        |> Option.iter (fun code ->
            activity.AddTag("msbuild.error.code", code)
            |> ignore)

        activity.SetStatus(ActivityStatusCode.Error, $"MSBuild {scope} failed")
        |> ignore

        activity

    let private activityForBuild (context: BuildContext) (b: Build) =
        let globalTags =
            [ Option.map (fun path -> "code.file.path", box path) (Option.ofObj b.LogFilePath)
              Option.map (fun version -> "msbuild.version", box version) (Option.ofObj b.MSBuildVersion) ]
            |> List.choose id
            |> Map

        let a =
            match context.Parent with
            | Some parent ->
                MyActivitySource.CreateActivity("MSBuild", ActivityKind.Internal, parent, tags = globalTags)
            | None when isNull Activity.Current ->
                MyActivitySource.CreateActivity("MSBuild", ActivityKind.Internal, ActivityContext(), tags = globalTags)
            | None ->
                MyActivitySource.CreateActivity(
                    "MSBuild",
                    ActivityKind.Internal,
                    Activity.Current.Context,
                    tags = globalTags
                )
            |> addTimeBounds b

        if context.IsCi then
            a.AddTag("cicd.pipeline.task.name", "MSBuild")
            |> ignore

            a.AddTag(
                "cicd.pipeline.task.run.result",
                if b.Succeeded then
                    "success"
                else
                    "failure"
            )
            |> ignore

        if not b.Succeeded then
            markFailure "build" (Option.ofObj b.FirstError) a
            |> ignore

        a.AddTag("msbuild.error.count", errorsIn b |> Seq.length)
        |> ignore

        a.AddTag("msbuild.warning.count", warningsIn b |> Seq.length)
        |> ignore

        a |> addDiagnosticEvents b |> start |> ignore

        Activity.Current <- a
        a

    let rec private logImport e (i: Import) =
        use iActivity =
            MyActivitySource.CreateActivity("MSBuild Import", ActivityKind.Internal)
            |> rawFilePath i.ImportedProjectFilePath
            |> lineNumber i
            |> columnNumber i
            |> tag "msbuild.import.path" i.ImportedProjectFilePath
            |> addTimeBounds e
            |> setType Import
            |> start

        if i.HasChildren then
            logChildImports e i.Children

        ()

    and private logNoImport e (i: NoImport) =
        use iActivity =
            MyActivitySource.CreateActivity("MSBuild Import", ActivityKind.Internal)
            |> sourceFilePath i
            |> lineNumber i
            |> columnNumber i
            |> tag "msbuild.import.skipped" true
            |> addTimeBounds e
            |> setType NoImport
            |> start

        let condition, evaluated = parseCondition i.Reason

        iActivity.AddTag("noimport.condition", condition)
        |> ignore

        evaluated
        |> Option.iter (fun e ->
            iActivity.AddTag("noimport.condition.evaluation", e)
            |> ignore)

        if i.HasChildren then
            logChildImports e i.Children

        ()

    and private logChildImports e (nodes: IList<BaseNode>) =
        for import in nodes do
            match import with
            | :? Import as i -> logImport e i
            | :? NoImport as ni -> logNoImport e ni
            | _ -> printfn $"unknown node type {import.TypeName}"

    let private logEvaluation (e: ProjectEvaluation) =
        use eActivity =
            MyActivitySource.CreateActivity("MSBuild Project Evaluation", ActivityKind.Internal)
            |> addTimeBounds e
            |> sourceFilePath e
            |> tag "msbuild.project.file.path" e.Name
            |> tag "msbuild.evaluation.id" e.Id
            |> BuildTelemetry.nodeId e
            |> addDiagnosticEvents e
            |> start

        if e.ImportsFolder.HasChildren then
            logChildImports e e.ImportsFolder.Children

        e.Id, (e.ProjectFile, eActivity.Context)

    [<Struct>]
    type TimeBounds =
        { StartTime: System.DateTime
          EndTime: System.DateTime }

    let private logEvaluations (e: NamedNode) =
        let evaluations =
            e.Children
            |> Seq.choose (function
                | :? ProjectEvaluation as p -> Some p
                | _ -> None)
            |> Seq.toArray

        if evaluations.Length > 0 then
            let firstEval =
                evaluations
                |> Seq.minBy (fun eval -> eval.StartTime)

            let lastEval =
                evaluations
                |> Seq.maxBy (fun eval -> eval.EndTime)

            let bounds =
                { StartTime = firstEval.StartTime
                  EndTime = lastEval.EndTime }

            use evalActivity =
                MyActivitySource.CreateActivity("MSBuild Evaluation", ActivityKind.Internal)
                |> addTimeBounds bounds
                |> start

            evaluations |> Seq.map logEvaluation |> Map.ofSeq
        else
            Map.empty

    type Project with
        member x.Targets =
            x.Children
            |> Seq.choose (function
                | :? Target as t -> Some t
                | _ -> None)

    type SkippedTaskDetails =
        { Name: string
          Condition: string
          Evaluation: string }

    let parseSkippedTask (message: string) =
        let taskPrefix = "Task \""
        let conditionPrefix = "\" skipped, due to false condition; "
        let separator = " was evaluated as "

        if
            isNull message
            || not (message.StartsWith(taskPrefix, StringComparison.Ordinal))
        then
            None
        else
            let nameEnd = message.IndexOf('"', taskPrefix.Length)

            if
                nameEnd < 0
                || not
                    (
                        message
                            .Substring(nameEnd)
                            .StartsWith(conditionPrefix, StringComparison.Ordinal)
                    )
            then
                None
            else
                let conditionStart = nameEnd + conditionPrefix.Length

                let conditionEnd =
                    message.IndexOf(separator, conditionStart, StringComparison.Ordinal)

                let evaluationStart = conditionEnd + separator.Length

                if conditionEnd < 0
                   || evaluationStart + 1 >= message.Length then
                    None
                else
                    Some
                        { Name = message.Substring(taskPrefix.Length, nameEnd - taskPrefix.Length)
                          Condition = message.Substring(conditionStart, conditionEnd - conditionStart)
                          Evaluation = message.Substring(evaluationStart, message.Length - evaluationStart - 1) }

    type TargetTask =
        | Task of Task
        | SkippedTask of SkippedTaskDetails

    type Target with
        member x.Tasks =
            x.Children
            |> Seq.choose (function
                | :? Task as t -> Some(Task t)
                | :? Message as m -> parseSkippedTask m.Text |> Option.map SkippedTask
                | _ -> None)


    let private childProjects (node: TreeNode) =
        let rec visit (current: TreeNode) =
            seq {
                for child in current.Children do
                    match child with
                    | :? Project as project -> yield project
                    | child when isSpanNode child -> ()
                    | :? TreeNode as child -> yield! visit child
                    | _ -> ()
            }

        visit node

    let rec logTask evaluations (t: Target) (task: TargetTask) =
        use tActivity =
            match task with
            | Task task ->
                let activity =
                    MyActivitySource.CreateActivity("MSBuild Task", ActivityKind.Internal)
                    |> addTimeBounds task
                    |> sourceFilePath task
                    |> lineNumber task
                    |> setType NodeType.Task
                    |> tag "msbuild.task.name" task.Name
                    |> tag "msbuild.task.assembly" task.FromAssembly
                    |> BuildTelemetry.nodeId task
                    |> BuildTelemetry.compilerTimings task

                let error = firstError task

                activity.AddTag(
                    "msbuild.task.result",
                    if error.IsSome then
                        "failure"
                    else
                        "success"
                )
                |> ignore

                error
                |> Option.iter (fun error -> markFailure "task" (Some error) activity |> ignore)

                activity |> addDiagnosticEvents task |> start
            | SkippedTask details ->
                // the message task doesn't have a start time, so we use the start time of the target to prevent the display from going all wonky
                let fakeBounds =
                    { StartTime = t.StartTime + TimeSpan.FromTicks 1
                      EndTime = t.StartTime + TimeSpan.FromTicks 2 }

                MyActivitySource.CreateActivity("MSBuild Task", ActivityKind.Internal)
                |> setType NodeType.Task
                |> tag "msbuild.task.name" details.Name
                |> tag "msbuild.task.result" "skip"
                |> tag "msbuild.task.skip.reason" "condition_false"
                |> tag "skiptask.condition" details.Condition
                |> tag "skiptask.condition.evaluation" details.Evaluation
                |> addTimeBounds fakeBounds
                |> start

        match task with
        | Task task ->
            for project in childProjects task do
                logProject evaluations project
        | SkippedTask _ -> ()

    and logTarget evaluations (t: Target) =
        use tActivity =
            let activity =
                MyActivitySource.CreateActivity("MSBuild Target", ActivityKind.Internal)
                |> addTimeBounds t
                |> sourceFilePath t
                |> tag "msbuild.target.name" t.Name
                |> setType Target
                |> BuildTelemetry.nodeId t
                |> BuildTelemetry.targetScheduling t

            if t.Skipped then
                activity.AddTag("msbuild.target.result", "skip")
                |> ignore
            elif not t.Succeeded then
                activity.AddTag("msbuild.target.result", "failure")
                |> ignore

                firstError t
                |> fun error -> markFailure "target" error activity |> ignore
            else
                activity.AddTag("msbuild.target.result", "success")
                |> ignore

            activity |> addDiagnosticEvents t |> start
        // todo: log inputs as tags?
        for task in t.Tasks do
            logTask evaluations t task

    and logProject (evaluations: Map<int, string * ActivityContext>) (p: Project) =
        let links =
            match Map.tryFind p.EvaluationId evaluations with
            | Some (path, context) when
                // StructuredLogger can fall back to the caller's evaluation ID.
                String.Equals(
                    path,
                    p.ProjectFile,
                    if OperatingSystem.IsWindows() then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal
                )
                && not (String.IsNullOrEmpty path)
                ->
                [ ActivityLink context ]
            | _ -> []

        use projectActivity =
            let activity =
                MyActivitySource.CreateActivity(
                    "MSBuild Project",
                    ActivityKind.Internal,
                    Activity.Current.Context,
                    links = links
                )
                |> addTimeBounds p
                |> sourceFilePath p
                |> tag "msbuild.project.file.path" p.SourceFilePath
                |> tag "msbuild.project.targets" p.TargetsText
                |> BuildTelemetry.nodeId p
                |> addGlobalProperties p

            if p.EvaluationId >= 0 then
                activity.SetTag("msbuild.evaluation.id", p.EvaluationId)
                |> ignore

            let failedTarget =
                p.Targets
                |> Seq.tryFind (fun target -> not target.Succeeded && not target.Skipped)

            match failedTarget, firstError p with
            | Some target, error ->
                activity.AddTag("msbuild.project.result", "failure")
                |> ignore

                (error
                 |> Option.orElseWith (fun () -> firstError target))
                |> fun error -> markFailure "project" error activity |> ignore
            | None, Some error ->
                activity.AddTag("msbuild.project.result", "failure")
                |> ignore

                markFailure "project" (Some error) activity
                |> ignore
            | None, None ->
                activity.AddTag("msbuild.project.result", "success")
                |> ignore

            activity |> addDiagnosticEvents p |> start
        // todo: log items as tags?
        // todo: log properties as tags?
        for target in p.Targets do
            logTarget evaluations target

    let private logExecution evaluations (p: Project seq) =
        let projects = p |> Seq.toArray

        if projects.Length > 0 then
            let firstExec = projects |> Seq.minBy (fun p -> p.StartTime)
            let lastExec = projects |> Seq.maxBy (fun p -> p.EndTime)

            let bounds =
                { StartTime = firstExec.StartTime
                  EndTime = lastExec.EndTime }

            use execActivity =
                MyActivitySource.CreateActivity("MSBuild Execution", ActivityKind.Internal)
                |> addTimeBounds bounds
                |> start

            for project in projects do
                logProject evaluations project

        ()


    let upload (context: BuildContext) (b: Build) =
        use rootActivity = activityForBuild context b

        let evaluations = logEvaluations b.EvaluationFolder

        logExecution
            evaluations
            (b.Children
             |> Seq.choose (function
                 | :? Project as p -> Some p
                 | _ -> None))
        // traverse the build, reporting things
        ()
