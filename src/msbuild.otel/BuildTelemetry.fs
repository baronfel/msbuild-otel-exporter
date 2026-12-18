namespace msbuild.otel

open Microsoft.Build.Framework
open Microsoft.Build.Logging.StructuredLogger
open System
open System.Diagnostics
open System.Globalization
open System.Text.RegularExpressions

module internal BuildTelemetry =
    let nodeId (node: TimedNode) (activity: Activity) =
        if node.NodeId > 0 then
            activity.SetTag("msbuild.node.id", node.NodeId)
            |> ignore

        activity

    let private targetSkipReason (target: Target) =
        let messages =
            seq {
                if
                    not (isNull target.OriginalNode)
                    && not (String.IsNullOrEmpty target.ParentTarget)
                then
                    // When a skipped target points to the original target, StructuredLogger stores a shortened message here.
                    yield $"Target \"{target.Name}\" {target.ParentTarget}"

                for child in target.Children do
                    match child with
                    | :? Message as message when not (isNull message.Text) -> yield message.Text
                    | _ -> ()
            }

        messages
        |> Seq.tryPick (fun message ->
            match Strings.GetTargetSkipReason message with
            | TargetSkipReason.ConditionWasFalse -> Some "condition_false"
            | TargetSkipReason.OutputsUpToDate -> Some "outputs_up_to_date"
            | TargetSkipReason.PreviouslyBuiltSuccessfully -> Some "previously_built_successfully"
            | TargetSkipReason.PreviouslyBuiltUnsuccessfully -> Some "previously_built_unsuccessfully"
            | _ -> None)
        |> Option.defaultValue "unknown"

    let targetScheduling (target: Target) (activity: Activity) =
        let buildReason =
            match target.TargetBuiltReason with
            | TargetBuiltReason.EntryTargets -> Some "entry"
            | TargetBuiltReason.DependsOn -> Some "depends_on"
            | TargetBuiltReason.BeforeTargets -> Some "before_targets"
            | TargetBuiltReason.AfterTargets -> Some "after_targets"
            | _ -> None

        buildReason
        |> Option.iter (fun reason ->
            activity.SetTag("msbuild.target.build.reason", reason)
            |> ignore)

        if
            isNull target.OriginalNode
            && not (String.IsNullOrEmpty target.ParentTarget)
        then
            activity.SetTag("msbuild.target.parent.name", target.ParentTarget)
            |> ignore

        if target.Skipped then
            activity.SetTag("msbuild.target.skip.reason", targetSkipReason target)
            |> ignore

        activity

    let private timingRow =
        Regex(@"^\s*(?<less><)?(?<seconds>\d+(?:[.,]\d+)?)\s+<?\d+\s+(?<name>\S.*)$")

    let private parseSeconds culture (value: string) =
        let parse provider =
            match Double.TryParse(value, NumberStyles.AllowDecimalPoint, provider) with
            | true, seconds when Double.IsFinite seconds && seconds >= 0. -> Some seconds
            | _ -> None

        parse culture
        |> Option.orElseWith (fun () -> parse CultureInfo.InvariantCulture)

    let private addCompilerComponent (activity: Activity) culture kind timestamp assembly (message: Message) =
        if not (isNull message.Text) then
            let row = timingRow.Match message.Text

            if row.Success then
                parseSeconds culture row.Groups["seconds"].Value
                |> Option.iter (fun seconds ->
                    let tags = ActivityTagsCollection()
                    tags.Add("msbuild.compiler.component.name", row.Groups["name"].Value)
                    tags.Add("msbuild.compiler.component.assembly", assembly)
                    tags.Add("msbuild.compiler.duration", seconds)

                    if row.Groups["less"].Success then
                        tags.Add("msbuild.compiler.duration.upper_bound", true)

                    activity.AddEvent(ActivityEvent($"msbuild.compiler.{kind}", timestamp, tags))
                    |> ignore)

    let private addCompilerReport (task: Task) (activity: Activity) totalResource kind (report: Folder) =
        let culture = CultureInfo.GetCultureInfo Strings.Culture

        let totalPattern =
            Strings.CreateRegex(Strings.GetString totalResource, 1, RegexOptions.None, capture = true)

        let timestamp = DateTimeOffset(task.EndTime.ToUniversalTime())

        for child in report.Children do
            match child with
            | :? Message as message when not (isNull message.Text) ->
                let total = totalPattern.Match(message.Text.Trim())

                if total.Success then
                    parseSeconds culture total.Groups["group0"].Value
                    |> Option.iter (fun seconds ->
                        activity.SetTag($"msbuild.compiler.{kind}.duration", seconds)
                        |> ignore)
            | :? Folder as assembly ->
                let assemblyRow = timingRow.Match assembly.Name

                if assemblyRow.Success then
                    let assemblyName = assemblyRow.Groups[ "name" ].Value.Split(',')[0]

                    for entry in assembly.Children do
                        match entry with
                        | :? Message as message ->
                            addCompilerComponent activity culture kind timestamp assemblyName message
                        | _ -> ()
            | _ -> ()

    let compilerTimings (task: Task) (activity: Activity) =
        if task.Name = "Csc" then
            let analyzer = task.FindChild<Folder>(Strings.AnalyzerReport)
            let generator = task.FindChild<Folder>(Strings.GeneratorReport)

            let struct (analyzer, generator) =
                if isNull analyzer && isNull generator then
                    CscTaskAnalyzer.Analyze task
                else
                    struct (analyzer, generator)

            if not (isNull analyzer) then
                addCompilerReport task activity "AnalyzerTotalExecutionTime" "analyzer" analyzer

            if not (isNull generator) then
                addCompilerReport task activity "GeneratorTotalExecutionTime" "generator" generator

        activity
