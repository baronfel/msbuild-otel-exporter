namespace msbuild.otel

open System
open Microsoft.Build.Framework
open Microsoft.Build.Logging.StructuredLogger
open Microsoft.Build.Utilities

type private LoggerSubscription =
    { EventSource: IEventSource
      Handler: AnyEventHandler
      Construction: Construction
      Context: BuildContext
      UseConsole: bool }

type LiveLogger() =
    inherit Logger(Verbosity = LoggerVerbosity.Diagnostic)

    let mutable subscription = None

    override this.Initialize(eventSource) =
        let context =
            match BuildContext.fromEnvironment () with
            | Ok context -> context
            | Error message -> raise (LoggerException message)

        let useConsole =
            match this.Parameters with
            | null
            | "" -> false
            | "console" -> true
            | value ->
                raise (
                    LoggerException(
                        $"Invalid OpenTelemetry logger parameter '{value}'. Use 'console' or omit the parameter for OTLP."
                    )
                )

        let construction = Construction()
        Strings.Initialize() |> ignore

        match eventSource with
        | :? IEventSource3 as source -> source.IncludeEvaluationMetaprojects()
        | _ -> ()

        let handler =
            AnyEventHandler (fun sender args ->
                match args with
                | :? BuildStartedEventArgs as e -> construction.BuildStarted(sender, e)
                | :? BuildFinishedEventArgs as e -> construction.BuildFinished(sender, e)
                | :? ProjectStartedEventArgs as e -> construction.ProjectStarted(sender, e)
                | :? ProjectFinishedEventArgs as e -> construction.ProjectFinished(sender, e)
                | :? TargetStartedEventArgs as e -> construction.TargetStarted(sender, e)
                | :? TargetFinishedEventArgs as e -> construction.TargetFinished(sender, e)
                | :? TaskStartedEventArgs as e -> construction.TaskStarted(sender, e)
                | :? TaskFinishedEventArgs as e -> construction.TaskFinished(sender, e)
                | :? BuildMessageEventArgs as e -> construction.MessageRaised(sender, e)
                | :? BuildWarningEventArgs as e -> construction.WarningRaised(sender, e)
                | :? BuildErrorEventArgs as e -> construction.ErrorRaised(sender, e)
                | :? CustomBuildEventArgs as e -> construction.CustomEventRaised(sender, e)
                | :? BuildStatusEventArgs as e -> construction.StatusEventRaised(sender, e)
                | _ -> ())

        eventSource.AnyEventRaised.AddHandler(handler)

        subscription <-
            Some
                { EventSource = eventSource
                  Handler = handler
                  Construction = construction
                  Context = context
                  UseConsole = useConsole }

    override _.Shutdown() =
        match subscription with
        | None -> ()
        | Some active ->
            subscription <- None
            active.EventSource.AnyEventRaised.RemoveHandler(active.Handler)
            active.Construction.Shutdown()

            if active.Construction.Build.EndTime
               <> DateTime.MinValue then
                let serviceName =
                    match Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") with
                    | name when not (String.IsNullOrWhiteSpace name) -> name
                    | _ -> "msbuild"

                let version = string (typeof<LiveLogger>.Assembly.GetName().Version)

                use provider =
                    Export.createProvider
                        active.Context
                        serviceName
                        version
                        active.UseConsole
                        (not active.UseConsole)
                        ignore

                Export.upload active.Context provider active.Construction.Build
