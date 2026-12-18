namespace msbuild.otel

open System
open OpenTelemetry
open OpenTelemetry.Resources
open OpenTelemetry.Trace

module Export =
    let createProvider (context: BuildContext) serviceName serviceVersion useConsole useOtlp configureOtlp =
        let builder =
            Sdk
                .CreateTracerProviderBuilder()
                .AddSource("msbuild")
                .SetSampler(AlwaysOnSampler())
                .SetResourceBuilder(
                    ResourceBuilder
                        .CreateDefault()
                        .AddService(serviceName = serviceName, serviceVersion = serviceVersion)
                        .AddAttributes(context.ResourceAttributes)
                )

        if useConsole then
            builder.AddConsoleExporter() |> ignore

        if useOtlp then
            builder.AddOtlpExporter(configureOtlp) |> ignore

        builder.Build()

    let upload (context: BuildContext) (provider: TracerProvider) minimumDuration build =
        Ingest.upload context minimumDuration build

        if not (provider.ForceFlush()) then
            Console.Error.WriteLine("Could not flush all OpenTelemetry spans.")
