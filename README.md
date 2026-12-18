# MSBuild Structured Log exporter for OpenTelemetry

## Table of Contents

- [About](#about)
- [Getting Started](#getting-started)
- [Usage](#usage)
- [Contributing](../CONTRIBUTING.md)

## About

This project exports MSBuild spans to OpenTelemetry. The Native AOT tool reads binary logs and includes a managed logger for live builds.

## Getting Started

### Prerequisites

Use the .NET 11 SDK to build this repository and to load the live logger with `dotnet msbuild` or `dotnet build`.

### Installing

Install the tool with `dotnet tool install --global msbuild.otel.harness`.

## Usage

### Export from a binary log

Run `msbsl-otel build.binlog --console` to export spans to the console.
Use `msbsl-otel --help` for all options:

* `--console`, to emit spans to stdout
* `--oltp-endpoint <endpoint>`, to emit spans to an OTLP-compatible instance
* `--oltp-header <oltp=header>`, to emit additional headers to an OTLP-compatible instance (for example authentication headers)

### Export during a build

Run `msbsl-otel logger` to print the complete MSBuild `-logger:` argument.
Pass the output as one argument to keep spaces in the DLL path intact.

PowerShell:

```powershell
dotnet build (msbsl-otel logger --console)
```

Bash:

```bash
dotnet build "$(msbsl-otel logger --console)"
```

The logger collects build events in memory and exports spans when the build ends. It does not need a binary log.
Omit `--console` to export through OTLP. Set `OTEL_EXPORTER_OTLP_ENDPOINT` to select the collector.
The logger also reads `OTEL_EXPORTER_OTLP_HEADERS` and `OTEL_SERVICE_NAME`.
Set `TRACEPARENT` and, optionally, `TRACESTATE` to link exported spans to a W3C trace.
For live builds that rewrite those variables, set `MSBUILD_OTEL_TRACEPARENT` and optionally `MSBUILD_OTEL_TRACESTATE` to preserve the caller's parent context.
The tool adds CI and VCS resource attributes when it detects GitHub Actions or Azure Pipelines.
For other CI systems, set their resource attributes with `OTEL_RESOURCE_ATTRIBUTES`.

### Exported data

Projects that an `MSBuild` task builds appear as child spans of that task.
Project spans include the `Configuration`, `Platform`, `TargetFramework`, and `RuntimeIdentifier` global properties when MSBuild sets them.
The tool does not export other global properties, because they can contain secrets.
Errors and warnings appear as `msbuild.error` and `msbuild.warning` events on the closest project, target, or task span.
The root span contains the `msbuild.error.count` and `msbuild.warning.count` attributes.

## Publishing

Configure a NuGet trusted publishing policy for `.github/workflows/release.yml`.
Add the NuGet account name to the `NUGET_USER` repository secret.

1. Move the released changes into a versioned and dated `CHANGELOG.md` section.
2. Push a matching tag that uses the `v<version>` format, such as `v1.2.3`.

The workflow builds Native AOT harness packages for Linux, Windows, and macOS. It builds x64 and ARM64 packages.
Pull requests run the same package build. Tagged releases publish the packages to NuGet and create a GitHub release.
The `msbuild.otel` library is not packaged separately.
