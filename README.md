# MSBuild Structured Log exporter for OpenTelemetry

## Table of Contents

- [About](#about)
- [Getting Started](#getting-started)
- [Usage](#usage)
- [Exported data](#exported-data)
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

The exporter uses StructuredLogger's filtered binary log reader. It requires MSBuild
binary log format version 18 or later and rejects truncated logs or unreadable records.
The reader still stores shared strings, which can account for most of the memory used by large logs.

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

## Exported data

Live builds and binary log replay export traces from the `msbuild` instrumentation scope. All spans have the `Internal` kind.
The exporter adds optional attributes only when the build supplies the data.

| Span | Data | Attributes |
|---|---|---|
| `MSBuild` | Build version and source binary log path | `msbuild.version`, `code.file.path` |
| `MSBuild` | Build-wide diagnostic counts | `msbuild.error.count`, `msbuild.warning.count` |
| `MSBuild` | CI task name (`MSBuild`) and result (`success` or `failure`) | `cicd.pipeline.task.name`, `cicd.pipeline.task.run.result` |
| `MSBuild Evaluation`, `MSBuild Execution` | Time from the first evaluation or project start to the last finish in that phase | No custom attributes |
| `MSBuild Project Evaluation` | Evaluation identity, worker node ID, and source path | `msbuild.evaluation.id`, `msbuild.node.id`, `msbuild.project.file.path`, `code.file.path` |
| `MSBuild Project` | Evaluation identity, worker node ID, project path, requested targets, and result (`success` or `failure`) | `msbuild.evaluation.id`, `msbuild.node.id`, `msbuild.project.file.path`, `msbuild.project.targets`, `msbuild.project.result`, `code.file.path` |
| `MSBuild Project` | Allowlisted global properties: `Configuration`, `Platform`, `TargetFramework`, and `RuntimeIdentifier` | `msbuild.project.configuration`, `msbuild.project.platform`, `msbuild.project.target_framework`, `msbuild.project.runtime_identifier` |
| `MSBuild Target` | Name, worker node ID, source path, and result (`success`, `failure`, or `skip`) | `msbuild.target.name`, `msbuild.node.id`, `code.file.path`, `msbuild.target.result`, `msbuild.type` |
| `MSBuild Target` | Scheduling reason (`entry`, `depends_on`, `before_targets`, or `after_targets`) and triggering target, if available | `msbuild.target.build.reason`, `msbuild.target.parent.name` |
| `MSBuild Target` | Skip reason (`condition_false`, `outputs_up_to_date`, `previously_built_successfully`, `previously_built_unsuccessfully`, or `unknown`) | `msbuild.target.skip.reason` |
| `MSBuild Task` | Name, assembly, worker node ID, source location, and result (`success`, `failure`, or `skip`) | `msbuild.task.name`, `msbuild.task.assembly`, `msbuild.node.id`, `code.file.path`, `code.line.number`, `msbuild.task.result`, `msbuild.type` |
| `MSBuild Task` | Skip reason (`condition_false`), condition, and evaluated condition, when the log contains a task skip message | `msbuild.task.skip.reason`, `skiptask.condition`, `skiptask.condition.evaluation` |
| `MSBuild Task` (`Csc`) | Roslyn's total analyzer and source generator time, in seconds | `msbuild.compiler.analyzer.duration`, `msbuild.compiler.generator.duration` |
| `MSBuild Import` | Imported path or skip information, plus source location | `msbuild.import.path`, `msbuild.import.skipped`, `noimport.condition`, `noimport.condition.evaluation`, `code.file.path`, `code.line.number`, `code.column.number`, `msbuild.type` |
| Failed build, project, target, or task | `Error` span status, error type, and MSBuild error code when available | `error.type`, `msbuild.error.code` |

Projects that an `MSBuild` task builds appear as child spans of that task.
An execution project span links to its matching project evaluation span when both are available. The link does not change the execution span's parent.
Worker node IDs show where work ran. The exporter does not report task yield or reacquire intervals because those are not recorded in the build log.

| Span event | Data | Event attributes |
|---|---|---|
| `msbuild.warning`, `msbuild.error` | MSBuild diagnostic on its nearest build, evaluation, project, target, or task span | `msbuild.diagnostic.code`, `msbuild.diagnostic.message`, `code.file.path`, `code.line.number`, `code.column.number` |
| `msbuild.compiler.analyzer`, `msbuild.compiler.generator` | Component time in seconds, reported at compiler completion. `upper_bound` is `true` for a value reported as less than the displayed time. | `msbuild.compiler.component.name`, `msbuild.compiler.component.assembly`, `msbuild.compiler.duration`, `msbuild.compiler.duration.upper_bound` |

Set `ReportAnalyzer=true` (for example, `-p:ReportAnalyzer=true`) to collect Roslyn timings. Replay can only export timings present in the binary log.
Analyzer time is cumulative and can exceed the compiler's wall-clock duration.
The exporter does not send arbitrary global properties. Review diagnostic messages, file paths, and skip conditions before exporting traces to a shared collector.

| Resource data | Attributes |
|---|---|
| Exporting service identity | `service.name`, `service.version`, `service.instance.id` |
| OpenTelemetry SDK identity | `telemetry.sdk.name`, `telemetry.sdk.language`, `telemetry.sdk.version` |
| Detected GitHub Actions or Azure Pipelines run | `cicd.pipeline.action.name`, `cicd.pipeline.name`, `cicd.pipeline.run.id`, `cicd.pipeline.run.url.full`, `cicd.worker.id`, `cicd.worker.name` |
| Detected source repository and revision | `vcs.repository.url.full`, `vcs.ref.head.revision`, `vcs.ref.head.name`, `vcs.ref.type` |
| User-defined resource values | Keys set in `OTEL_RESOURCE_ATTRIBUTES` |

## Publishing

Configure a NuGet trusted publishing policy for `.github/workflows/release.yml`.
Add the NuGet account name to the `NUGET_USER` repository secret.

1. Move the released changes into a versioned and dated `CHANGELOG.md` section.
2. Push a matching tag that uses the `v<version>` format, such as `v1.2.3`.

The workflow builds Native AOT harness packages for Linux, Windows, and macOS. It builds x64 and ARM64 packages.
Pull requests run the same package build. Tagged releases publish the packages to NuGet and create a GitHub release.
The `msbuild.otel` library is not packaged separately.
