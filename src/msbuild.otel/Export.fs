namespace msbuild.otel

open Microsoft.Extensions.Logging
open OpenTelemetry
open OpenTelemetry.Exporter
open OpenTelemetry.Logs
open OpenTelemetry.Metrics
open OpenTelemetry.Resources
open OpenTelemetry.Trace
open System

/// Owns the OpenTelemetry providers for the selected signals.
type Exporters internal (tracerProvider: TracerProvider, meterProvider: MeterProvider, loggerFactory: ILoggerFactory) =
    member internal _.TracerProvider = tracerProvider
    member internal _.MeterProvider = meterProvider
    member internal _.LoggerFactory = loggerFactory

    interface IDisposable with
        member _.Dispose() =
            // Dispose flushes the batched log exporter.
            if not (isNull loggerFactory) then
                loggerFactory.Dispose()

            if not (isNull meterProvider) then
                meterProvider.Dispose()

            if not (isNull tracerProvider) then
                tracerProvider.Dispose()

module Export =
    let private resource (context: BuildContext) serviceName (serviceVersion: string) =
        ResourceBuilder
            .CreateDefault()
            .AddService(serviceName = serviceName, serviceVersion = serviceVersion)
            .AddAttributes(context.ResourceAttributes)

    let create
        (context: BuildContext)
        (signals: Signals)
        serviceName
        serviceVersion
        useConsole
        useOtlp
        (configureOtlp: OtlpExporterOptions -> unit)
        =
        let tracerProvider =
            if signals.Traces then
                let builder =
                    Sdk
                        .CreateTracerProviderBuilder()
                        .AddSource(BuildSignals.Name)
                        .SetSampler(AlwaysOnSampler())
                        .SetResourceBuilder(resource context serviceName serviceVersion)

                if useConsole then
                    builder.AddConsoleExporter() |> ignore

                if useOtlp then
                    builder.AddOtlpExporter(Action<_> configureOtlp)
                    |> ignore

                builder.Build()
            else
                null

        let meterProvider =
            if signals.Metrics then
                let builder =
                    Sdk
                        .CreateMeterProviderBuilder()
                        .AddMeter(BuildSignals.Name)
                        .SetResourceBuilder(resource context serviceName serviceVersion)

                if useConsole then
                    builder.AddConsoleExporter() |> ignore

                if useOtlp then
                    builder.AddOtlpExporter(Action<_> configureOtlp)
                    |> ignore

                builder.Build()
            else
                null

        let loggerFactory =
            if signals.Logs then
                LoggerFactory.Create (fun logging ->
                    logging.AddOpenTelemetry (fun options ->
                        options.IncludeFormattedMessage <- true

                        options
                            .SetResourceBuilder(resource context serviceName serviceVersion)
                            .AddProcessor(new BuildSignals.TimestampProcessor())
                        |> ignore

                        if useConsole then
                            options.AddConsoleExporter() |> ignore

                        if useOtlp then
                            options.AddOtlpExporter(Action<_> configureOtlp)
                            |> ignore)
                    |> ignore)
            else
                null

        new Exporters(tracerProvider, meterProvider, loggerFactory)

    /// Exports the build through the providers that exporters owns.
    let upload (context: BuildContext) (exporters: Exporters) minimumDuration build =
        let settings: Ingest.ExportSettings =
            { MinimumDuration = minimumDuration
              Traces = not (isNull exporters.TracerProvider)
              Logger =
                if isNull exporters.LoggerFactory then
                    null
                else
                    exporters.LoggerFactory.CreateLogger BuildSignals.Name }

        Ingest.upload context settings build

        if
            not (isNull exporters.TracerProvider)
            && not (exporters.TracerProvider.ForceFlush())
        then
            Console.Error.WriteLine("Could not flush all OpenTelemetry spans.")

        if
            not (isNull exporters.MeterProvider)
            && not (exporters.MeterProvider.ForceFlush())
        then
            Console.Error.WriteLine("Could not flush all OpenTelemetry metrics.")
