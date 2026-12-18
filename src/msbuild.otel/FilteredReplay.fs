namespace msbuild.otel

open Microsoft.Build.Framework
open Microsoft.Build.Logging.StructuredLogger
open System
open System.Collections.Generic
open System.IO

module FilteredReplay =
    let private keepEvent (metadata: BinaryLogEventMetadata) =
        match metadata.RecordKind with
        | BinaryLogRecordKind.TaskParameter
        | BinaryLogRecordKind.TaskCommandLine
        | BinaryLogRecordKind.PropertyReassignment
        | BinaryLogRecordKind.PropertyInitialValueSet
        | BinaryLogRecordKind.EnvironmentVariableRead
        | BinaryLogRecordKind.FileUsed
        | BinaryLogRecordKind.BuildCheckTracing
        | BinaryLogRecordKind.BuildCheckAcquisition
        | BinaryLogRecordKind.MSBuildServerLifecycle
        | BinaryLogRecordKind.AssemblyResolutionSearchTrace
        | BinaryLogRecordKind.AssemblyConflictDependencyDetails -> false
        | _ -> true

    let private taskKey (context: BuildEventContext) =
        struct (context.ProjectContextId, context.TaskId)

    let private projectProperties (properties: IDictionary<string, string>) =
        let selected = Dictionary<string, string>()

        if not (isNull properties) then
            for name, _ in Ingest.projectGlobalProperties do
                properties
                |> Seq.tryFind (fun property ->
                    String.Equals(name, property.Key, StringComparison.OrdinalIgnoreCase)
                    && not (String.IsNullOrEmpty property.Value))
                |> Option.iter (fun property -> selected.Add(property.Key, property.Value))

        selected

    let private replay (reader: BinLogReader) filePath =
        let construction = Construction()
        let build = construction.Build
        let messageTasks = Dictionary<struct (int * int), string>()
        let mutable readError = None

        Strings.Initialize()
        build.LogFilePath <- filePath

        reader.EventFilter <- BinaryLogEventFilter keepEvent

        reader.add_OnFileFormatVersionRead (
            Action<int> (fun version ->
                // Version 18 introduced length-framed records.
                if version < 18 then
                    raise (NotSupportedException($"Binary log format {version} does not support filtered replay."))

                build.FileFormatVersion <- version
                build.StringTable.NormalizeLineEndings <- false
                build.StringTable.HasDeduplicatedStrings <- true)
        )

        reader.add_OnException (
            Action<Exception> (fun error ->
                if readError.IsNone then
                    readError <- Some error.Message)
        )

        reader.add_RecoverableReadError (
            Action<BinaryLogReaderErrorEventArgs> (fun error ->
                if readError.IsNone then
                    readError <- Some(error.GetFormattedMessage()))
        )

        reader.AnyEventRaised.AddHandler(
            AnyEventHandler (fun sender args ->
                match args with
                | :? BuildStartedEventArgs as e ->
                    construction.BuildStarted(sender, BuildStartedEventArgs(null, null, e.Timestamp))
                | :? BuildFinishedEventArgs as e -> construction.BuildFinished(sender, e)
                | :? ProjectStartedEventArgs as e ->
                    let project =
                        ProjectStartedEventArgs(
                            e.ProjectId,
                            null,
                            null,
                            e.ProjectFile,
                            e.TargetNames,
                            null,
                            null,
                            e.ParentProjectBuildEventContext,
                            e.Timestamp,
                            BuildEventContext = e.BuildEventContext
                        )

                    construction.ProjectStarted(sender, project)

                    let node = construction.GetProject(e.BuildEventContext.ProjectContextId)
                    node.GlobalProperties <- projectProperties e.GlobalProperties
                | :? ProjectFinishedEventArgs as e -> construction.ProjectFinished(sender, e)
                | :? TargetStartedEventArgs as e -> construction.TargetStarted(sender, e)
                | :? TargetFinishedEventArgs as e ->
                    e.TargetOutputs <- null
                    construction.TargetFinished(sender, e)
                | :? TaskStartedEventArgs as e ->
                    construction.TaskStarted(sender, e)

                    if e.TaskName = "Message"
                       || e.TaskName = "Csc"
                       || e.TaskName = "RestoreTask" then
                        messageTasks[taskKey e.BuildEventContext] <- e.TaskName
                | :? TaskFinishedEventArgs as e ->
                    construction.TaskFinished(sender, e)

                    messageTasks.Remove(taskKey e.BuildEventContext)
                    |> ignore
                | :? TargetSkippedEventArgs as e -> construction.MessageRaised(sender, e)
                | :? ProjectImportedEventArgs as e -> construction.MessageRaised(sender, e)
                | :? CriticalBuildMessageEventArgs as e -> construction.MessageRaised(sender, e)
                | :? BuildMessageEventArgs as e ->
                    match e.BuildEventContext with
                    | null -> ()
                    | context when context.TaskId > 0 ->
                        let key = taskKey context

                        match messageTasks.TryGetValue key with
                        | true, taskName ->
                            construction.MessageRaised(sender, e)

                            // Only the first message affects the name of a Message task span.
                            if taskName = "Message" then
                                let task =
                                    construction
                                        .GetProject(context.ProjectContextId)
                                        .GetTaskById(context.TaskId)

                                if not (isNull (task.FindChild<Message>())) then
                                    messageTasks.Remove key |> ignore
                        | _ -> ()
                    | context when context.TargetId > 0 ->
                        let text = e.Message

                        if
                            not (String.IsNullOrEmpty text)
                            && (text.StartsWith("Task \"", StringComparison.Ordinal)
                                || Strings.TaskFoundRegex.IsMatch text
                                || Strings.TaskFoundFromFactoryRegex.IsMatch text)
                        then
                            construction.MessageRaised(sender, e)
                    | context when context.ProjectContextId > 0 ->
                        let text = e.Message

                        if
                            not (String.IsNullOrEmpty text)
                            && Strings.GetTargetSkipReason(text)
                               <> TargetSkipReason.None
                        then
                            construction.MessageRaised(sender, e)
                    | _ ->
                        if
                            not (isNull e.Message)
                            && e.Message.StartsWith(Strings.MSBuildVersionPrefix, StringComparison.Ordinal)
                        then
                            construction.MessageRaised(sender, e)
                | :? BuildWarningEventArgs as e -> construction.WarningRaised(sender, e)
                | :? BuildErrorEventArgs as e -> construction.ErrorRaised(sender, e)
                | :? ProjectEvaluationStartedEventArgs as e -> construction.StatusEventRaised(sender, e)
                | :? ProjectEvaluationFinishedEventArgs as e ->
                    e.GlobalProperties <- null
                    e.Properties <- null
                    e.Items <- null
                    construction.StatusEventRaised(sender, e)
                | _ -> ())
        )

        reader.Replay(filePath: string)

        match readError with
        | Some message -> Result.Error message
        | None when reader.HasEncounteredTruncation -> Result.Error "The binary log is truncated."
        | None when
            build.StartTime = DateTime.MinValue
            || build.EndTime = DateTime.MinValue
            ->
            Result.Error "The binary log is missing a build start or finish event."
        | None ->
            construction.Shutdown()
            build.WaitForBackgroundTasks()

            // Construction puts projection failures directly on the build, outside its diagnostic folders.
            match build.FindChild<Error>() with
            | null -> Ok build
            | error -> Result.Error error.Text

    let read filePath =
        try
            replay (BinLogReader()) filePath
        with
        | :? InvalidDataException as error -> Result.Error error.Message
        | :? IOException as error -> Result.Error error.Message
        | :? NotSupportedException as error -> Result.Error error.Message
