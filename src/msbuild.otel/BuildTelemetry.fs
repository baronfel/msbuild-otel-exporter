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

    // MSBuild writes these fixed English pass descriptions into the profiler data.
    let private evaluationPasses =
        dict [ "Total evaluation", "total"
               "Total evaluation for globbing", "globbing"
               "Initial properties (pass 0)", "initial_properties"
               "Properties (pass 1)", "properties"
               "Item definition groups (pass 2)", "item_definition_groups"
               "Items (pass 3)", "items"
               "Lazy items (pass 3.1)", "lazy_items"
               "Using tasks (pass 4)", "using_tasks"
               "Targets (pass 5)", "targets" ]

    let private evaluationPass (description: string) =
        match description with
        | null -> None
        | description ->
            match evaluationPasses.TryGetValue description with
            | true, pass -> Some pass
            | _ -> None

    [<Literal>]
    let private MaxProfiledLocations = 10

    let private profileEntries (evaluation: ProjectEvaluation) =
        let entries = ResizeArray<EvaluationProfileEntry>()

        let rec visit (node: TreeNode) =
            if node.HasChildren then
                for child in node.Children do
                    match child with
                    | :? EvaluationProfileEntry as entry ->
                        entries.Add entry
                        visit entry
                    | _ -> ()

        visit evaluation
        entries

    /// Adds data from MSBuild's -profileevaluation switch when the build recorded it.
    let evaluationProfile (evaluation: ProjectEvaluation) (activity: Activity) =
        let entries = profileEntries evaluation

        for entry in entries do
            if isNull entry.SourceFilePath then
                evaluationPass entry.EvaluationPassDescription
                |> Option.iter (fun pass ->
                    activity.SetTag(
                        $"msbuild.evaluation.pass.{pass}.duration",
                        entry.ProfiledLocation.InclusiveTime.TotalSeconds
                    )
                    |> ignore)

        let timestamp = DateTimeOffset(evaluation.EndTime.ToUniversalTime())

        entries
        |> Seq.filter (fun entry -> not (isNull entry.SourceFilePath))
        |> Seq.sortByDescending (fun entry -> entry.ProfiledLocation.ExclusiveTime)
        |> Seq.truncate MaxProfiledLocations
        |> Seq.iter (fun entry ->
            let location = entry.ProfiledLocation
            let tags = ActivityTagsCollection()

            tags.Add("msbuild.evaluation.location.kind", entry.Kind.ToString().ToLowerInvariant())
            tags.Add("code.file.path", entry.SourceFilePath)

            entry.LineNumber
            |> Option.ofNullable
            |> Option.filter (fun line -> line > 0)
            |> Option.iter (fun line -> tags.Add("code.line.number", line))

            evaluationPass entry.EvaluationPassDescription
            |> Option.iter (fun pass -> tags.Add("msbuild.evaluation.pass", pass))

            if not (String.IsNullOrEmpty entry.ElementName) then
                tags.Add("msbuild.evaluation.location.element", entry.ElementName)

            if not (String.IsNullOrEmpty entry.ElementDescription) then
                // Element descriptions repeat the XML, so a target location can include its whole body.
                tags.Add(
                    "msbuild.evaluation.location.description",
                    TextUtilities.ShortenValue(entry.ElementDescription, "...", maxChars = 256)
                )

            tags.Add("msbuild.evaluation.location.exclusive_duration", location.ExclusiveTime.TotalSeconds)
            tags.Add("msbuild.evaluation.location.inclusive_duration", location.InclusiveTime.TotalSeconds)

            if location.NumberOfHits > 0 then
                tags.Add("msbuild.evaluation.location.hits", location.NumberOfHits)

            activity.AddEvent(ActivityEvent("msbuild.evaluation.location", timestamp, tags))
            |> ignore)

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

    // NuGet writes these messages in English unless the build uses a localized NuGet.
    let private restoredProject =
        Regex(
            @"^Restored (?<path>.+) \(in (?<value>\d[\d.,]*) (?<unit>ms|sec|min|hr)\)\.$",
            RegexOptions.CultureInvariant
        )

    let private noOpProject =
        Regex(@"^The restore inputs for '(?<name>.+)' have (?<unchanged>not )?changed\.", RegexOptions.CultureInvariant)

    let private restoreConcurrency =
        Regex(@"^Running restore with (?<jobs>\d+) concurrent jobs\.$", RegexOptions.CultureInvariant)

    let private httpResponse =
        Regex(@"^(?<status>[A-Za-z]+) (?<url>https?://\S+) (?<ms>\d+)ms$", RegexOptions.CultureInvariant)

    let private httpCache =
        Regex(@"^CACHE https?://\S+$", RegexOptions.CultureInvariant)

    let private parseRestoreDuration culture (value: string) (unit: string) =
        let parse provider =
            match Double.TryParse(value, NumberStyles.Number, provider) with
            | true, number when Double.IsFinite number && number >= 0. -> Some number
            | _ -> None

        parse culture
        |> Option.orElseWith (fun () -> parse CultureInfo.InvariantCulture)
        |> Option.map (fun number ->
            match unit with
            | "ms" -> number / 1000.
            | "sec" -> number
            | "min" -> number * 60.
            | _ -> number * 3600.)

    let private restoreMessages (task: Task) =
        let messages = ResizeArray<Message>()

        task.VisitAllChildren<Message> (fun message ->
            if not (isNull message.Text) then
                messages.Add message)

        messages

    /// Adds NuGet restore results from the messages of a RestoreTask.
    let restoreTelemetry (task: Task) (activity: Activity) =
        if task.Name = "RestoreTask" then
            let culture = CultureInfo.GetCultureInfo Strings.Culture

            let noOpProjects =
                Collections.Generic.Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)

            let restored = ResizeArray<Message * string * float>()
            let mutable upToDate = false
            let mutable httpRequests = 0
            let mutable httpCacheHits = 0
            let mutable httpDuration = 0L

            for message in restoreMessages task do
                let text = message.Text.Trim()

                if text = "All projects are up-to-date for restore." then
                    upToDate <- true
                else
                    let noOp = noOpProject.Match text
                    let project = restoredProject.Match text
                    let concurrency = restoreConcurrency.Match text
                    let response = httpResponse.Match text

                    if noOp.Success then
                        noOpProjects[noOp.Groups["name"].Value] <- noOp.Groups["unchanged"].Success
                    elif project.Success then
                        parseRestoreDuration culture project.Groups["value"].Value project.Groups["unit"].Value
                        |> Option.iter (fun seconds -> restored.Add(message, project.Groups["path"].Value, seconds))
                    elif concurrency.Success then
                        activity.SetTag("msbuild.restore.concurrency", Int32.Parse concurrency.Groups["jobs"].Value)
                        |> ignore
                    elif response.Success then
                        match Int64.TryParse response.Groups["ms"].Value with
                        | true, milliseconds ->
                            httpRequests <- httpRequests + 1
                            httpDuration <- httpDuration + milliseconds
                        | _ -> ()
                    elif httpCache.IsMatch text then
                        httpCacheHits <- httpCacheHits + 1

            if restored.Count > 0 then
                activity.SetTag("msbuild.restore.project.count", restored.Count)
                |> ignore

            if restored.Count > 0 || noOpProjects.Count > 0 then
                activity.SetTag("msbuild.restore.no_op.count", noOpProjects.Values |> Seq.filter id |> Seq.length)
                |> ignore

            if upToDate then
                activity.SetTag("msbuild.restore.up_to_date", true)
                |> ignore

            if httpRequests > 0 || httpCacheHits > 0 then
                activity.SetTag("msbuild.restore.http.request.count", httpRequests)
                |> ignore

                activity.SetTag("msbuild.restore.http.cache_hit.count", httpCacheHits)
                |> ignore

                activity.SetTag("msbuild.restore.http.duration", float httpDuration / 1000.)
                |> ignore

            for message, path, seconds in restored do
                let tags = ActivityTagsCollection()
                tags.Add("code.file.path", path)
                tags.Add("msbuild.restore.duration", seconds)

                // NuGet names restore input state only by project name.
                match noOpProjects.TryGetValue(IO.Path.GetFileNameWithoutExtension path) with
                | true, noOp -> tags.Add("msbuild.restore.no_op", noOp)
                | _ -> ()

                let timestamp =
                    if message.Timestamp = DateTime.MinValue then
                        task.EndTime
                    else
                        message.Timestamp

                activity.AddEvent(
                    ActivityEvent("msbuild.restore.project", DateTimeOffset(timestamp.ToUniversalTime()), tags)
                )
                |> ignore

        activity
