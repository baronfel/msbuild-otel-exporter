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
      UseConsole: bool
      MinimumDuration: TimeSpan }

type private LoggerParameters =
    { UseConsole: bool
      MinimumDuration: TimeSpan
      ProfileEvaluation: bool }

module private LoggerParameters =
    [<Literal>]
    let ProfileEvaluation = "ProfileEvaluation"

    let parse (parameters: string) =
        let invalid (value: string) =
            LoggerException(
                $"Invalid OpenTelemetry logger parameter '{value}'. Use 'console', '{ProfileEvaluation}', or '{SpanDuration.LoggerParameterName}=<milliseconds>', separated by ';'."
            )

        let parameters =
            match parameters with
            | null -> [||]
            | value ->
                value.Split(
                    ';',
                    StringSplitOptions.RemoveEmptyEntries
                    ||| StringSplitOptions.TrimEntries
                )

        (({ UseConsole = false
            MinimumDuration = TimeSpan.Zero
            ProfileEvaluation = false }: LoggerParameters),
         parameters)
        ||> Array.fold (fun settings parameter ->
            if parameter.Equals("console", StringComparison.OrdinalIgnoreCase) then
                { settings with UseConsole = true }
            elif parameter.Equals(ProfileEvaluation, StringComparison.OrdinalIgnoreCase) then
                { settings with ProfileEvaluation = true }
            else
                match parameter.Split('=', 2, StringSplitOptions.TrimEntries) with
                | [| name; value |] when
                    name.Equals
                        (
                            SpanDuration.LoggerParameterName,
                            StringComparison.OrdinalIgnoreCase
                        )
                    ->
                    match SpanDuration.tryParseMilliseconds value with
                    | Some duration -> { settings with MinimumDuration = duration }
                    | None -> raise (invalid parameter)
                | _ -> raise (invalid parameter))

type LiveLogger() =
    inherit Logger(Verbosity = LoggerVerbosity.Diagnostic)

    let mutable subscription = None

    override this.Initialize(eventSource) =
        let context =
            match BuildContext.fromEnvironment () with
            | Ok context -> context
            | Error message -> raise (LoggerException message)

        let parameters = LoggerParameters.parse this.Parameters

        let construction = Construction()
        Strings.Initialize() |> ignore

        match eventSource with
        | :? IEventSource3 as source ->
            source.IncludeEvaluationMetaprojects()

            // Profiling slows every evaluation and also adds data for other loggers, so it is opt-in.
            if parameters.ProfileEvaluation then
                source.IncludeEvaluationProfiles()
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
                  UseConsole = parameters.UseConsole
                  MinimumDuration = parameters.MinimumDuration }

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

                Export.upload active.Context provider active.MinimumDuration active.Construction.Build
