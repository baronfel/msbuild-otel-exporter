namespace msbuild.otel

open System
open OpenTelemetry
open OpenTelemetry.Resources
open OpenTelemetry.Trace

module Export =
    let createProvider serviceName serviceVersion useConsole useOtlp configureOtlp =
        let builder =
            Sdk
                .CreateTracerProviderBuilder()
                .AddSource("msbuild")
                .SetSampler(AlwaysOnSampler())
                .SetResourceBuilder(
                    ResourceBuilder
                        .CreateDefault()
                        .AddService(serviceName = serviceName, serviceVersion = serviceVersion)
                )

        if useConsole then
            builder.AddConsoleExporter() |> ignore

        if useOtlp then
            builder.AddOtlpExporter(configureOtlp) |> ignore

        builder.Build()

    let upload (provider: TracerProvider) build =
        build |> Ingest.analyze |> Ingest.upload

        if not (provider.ForceFlush()) then
            Console.Error.WriteLine("Could not flush all OpenTelemetry spans.")
