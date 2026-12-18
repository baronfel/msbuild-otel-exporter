namespace msbuild.otel

open Microsoft.Build.Logging.StructuredLogger
open Microsoft.Extensions.Logging
open OpenTelemetry
open OpenTelemetry.Logs
open System
open System.Collections.Generic
open System.Diagnostics.Metrics

/// The OpenTelemetry signals to export.
type Signals =
    { Traces: bool
      Metrics: bool
      Logs: bool }

    static member All =
        { Traces = true
          Metrics = true
          Logs = true }

    member x.Any = x.Traces || x.Metrics || x.Logs

module internal BuildSignals =
    [<Literal>]
    let Name = "msbuild"

    let private meter = new Meter(Name)

    // The default histogram boundaries suit milliseconds. These suit build durations in seconds.
    let private durationAdvice =
        InstrumentAdvice<float>(
            HistogramBucketBoundaries =
                [| 0.001
                   0.005
                   0.01
                   0.025
                   0.05
                   0.1
                   0.25
                   0.5
                   1.
                   2.5
                   5.
                   10.
                   30.
                   60.
                   120.
                   300.
                   600.
                   1800. |]
        )

    let private histogram name description =
        meter.CreateHistogram<float>(name, "s", description, null, durationAdvice)

    let private buildDuration =
        histogram "msbuild.build.duration" "Duration of an MSBuild build."

    let private evaluationDuration =
        histogram "msbuild.evaluation.duration" "Duration of a project evaluation."

    let private projectDuration =
        histogram "msbuild.project.duration" "Duration of a project build request."

    let private targetDuration =
        histogram "msbuild.target.duration" "Duration of a target."

    let private taskDuration = histogram "msbuild.task.duration" "Duration of a task."

    let private diagnostics =
        meter.CreateCounter<int64>("msbuild.diagnostics", "{diagnostic}", "Number of MSBuild errors and warnings.")

    let inline private seconds (node: TimedNode) =
        max 0. (node.EndTime - node.StartTime).TotalSeconds

    let inline private pair (name: string) (value: obj) = KeyValuePair<string, obj>(name, value)

    let result failed = if failed then "failure" else "success"

    let recordBuild (build: Build) =
        buildDuration.Record(seconds build, pair "msbuild.build.result" (result (not build.Succeeded)))

    let recordEvaluation (evaluation: ProjectEvaluation) =
        evaluationDuration.Record(seconds evaluation, pair "msbuild.project.file.path" evaluation.ProjectFile)

    let recordProject (project: Project) failed =
        projectDuration.Record(
            seconds project,
            pair "msbuild.project.file.path" project.ProjectFile,
            pair "msbuild.project.result" (result failed)
        )

    let recordTarget (target: Target) (targetResult: string) =
        targetDuration.Record(
            seconds target,
            pair "msbuild.target.name" target.Name,
            pair "msbuild.target.result" targetResult
        )

    let recordTask (task: Task) failed =
        taskDuration.Record(
            seconds task,
            pair "msbuild.task.name" task.Name,
            pair "msbuild.task.result" (result failed)
        )

    [<Literal>]
    let private TimestampAttribute = "msbuild.otel.timestamp"

    /// Gives a log record the time that MSBuild reported the diagnostic, instead of the export time.
    type TimestampProcessor() =
        inherit BaseProcessor<LogRecord>()

        override _.OnEnd(record) =
            match record.Attributes with
            | null -> ()
            | attributes ->
                let mutable timestamp = None

                let remaining =
                    attributes
                    |> Seq.filter (fun attribute ->
                        match attribute.Value with
                        | :? DateTime as value when attribute.Key = TimestampAttribute ->
                            timestamp <- Some value
                            false
                        | _ -> true)
                    |> Seq.toArray

                timestamp
                |> Option.iter (fun value ->
                    record.Timestamp <- value
                    record.Attributes <- remaining)

    let private formatter =
        Func<List<KeyValuePair<string, obj>>, exn, string> (fun attributes _ ->
            attributes
            |> Seq.tryFind (fun attribute -> attribute.Key = "msbuild.diagnostic.message")
            |> Option.map (fun attribute -> string attribute.Value)
            |> Option.defaultValue "")

    /// Records a diagnostic as a metric and, when logger is not null, as a log record.
    let recordDiagnostic (logger: ILogger) (diagnostic: AbstractDiagnostic) (fallbackTime: DateTime) =
        let severity, level, eventId =
            match diagnostic with
            | :? Error -> "error", LogLevel.Error, EventId(1, "msbuild.error")
            | _ -> "warning", LogLevel.Warning, EventId(2, "msbuild.warning")

        let hasCode = not (String.IsNullOrEmpty diagnostic.Code)

        if hasCode then
            diagnostics.Add(
                1L,
                pair "msbuild.diagnostic.severity" severity,
                pair "msbuild.diagnostic.code" diagnostic.Code
            )
        else
            diagnostics.Add(1L, pair "msbuild.diagnostic.severity" severity)

        if not (isNull logger) then
            let attributes = List<KeyValuePair<string, obj>>()

            if hasCode then
                attributes.Add(pair "msbuild.diagnostic.code" diagnostic.Code)

            if not (String.IsNullOrEmpty diagnostic.Text) then
                attributes.Add(pair "msbuild.diagnostic.message" diagnostic.Text)

            if not (String.IsNullOrEmpty diagnostic.File) then
                attributes.Add(pair "code.file.path" diagnostic.File)

            if diagnostic.LineNumber > 0 then
                attributes.Add(pair "code.line.number" diagnostic.LineNumber)

            if diagnostic.ColumnNumber > 0 then
                attributes.Add(pair "code.column.number" diagnostic.ColumnNumber)

            if not (String.IsNullOrEmpty diagnostic.ProjectFile) then
                attributes.Add(pair "msbuild.project.file.path" diagnostic.ProjectFile)

            let timestamp =
                if diagnostic.Timestamp = DateTime.MinValue then
                    fallbackTime
                else
                    diagnostic.Timestamp

            attributes.Add(pair TimestampAttribute (timestamp.ToUniversalTime()))
            logger.Log(level, eventId, attributes, null, formatter)
