# MSBuild Structured Log exporter for OpenTelemetry

## Table of Contents

- [About](#about)
- [Getting Started](#getting-started)
- [Usage](#usage)
- [Exported data](#exported-data): [Traces](#traces), [Metrics](#metrics), [Logs](#logs), [Resource attributes](#resource-attributes)
- [Contributing](../CONTRIBUTING.md)

## About

This project exports MSBuild builds to OpenTelemetry as traces, metrics, and logs. The Native AOT tool reads binary logs and includes a managed logger for live builds.

## Getting Started

### Prerequisites

Use the .NET 11 SDK to build this repository and to load the live logger with `dotnet msbuild` or `dotnet build`.

### Installing

Install the tool with `dotnet tool install --global msbuild.otel.harness`.

## Usage

### Export from a binary log

Run `msbsl-otel build.binlog --console` to export telemetry to the console.
Use `msbsl-otel --help` for all options:

* `--console`, to emit telemetry to stdout
* `--oltp-endpoint <endpoint>`, to emit telemetry to an OTLP-compatible instance
* `--oltp-header <oltp=header>`, to emit additional headers to an OTLP-compatible instance (for example authentication headers)
* `--min-span-duration-ms <milliseconds>`, to omit short spans (see [Span duration threshold](#span-duration-threshold))
* `--traces <true|false>`, `--metrics <true|false>`, and `--logs <true|false>`, to select signals (see [Signals](#signals))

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

The logger collects build events in memory and exports telemetry when the build ends. It does not need a binary log.
Omit `--console` to export through OTLP. Set `OTEL_EXPORTER_OTLP_ENDPOINT` to select the collector.
The logger also reads `OTEL_EXPORTER_OTLP_HEADERS` and `OTEL_SERVICE_NAME`.
Set `TRACEPARENT` and, optionally, `TRACESTATE` to link exported spans to a W3C trace.
For live builds that rewrite those variables, set `MSBUILD_OTEL_TRACEPARENT` and optionally `MSBUILD_OTEL_TRACESTATE` to preserve the caller's parent context.
The tool adds CI and VCS resource attributes when it detects GitHub Actions or Azure Pipelines.
For other CI systems, set their resource attributes with `OTEL_RESOURCE_ATTRIBUTES`.

### Signals

The tool and the logger export traces, metrics, and logs by default. Disable a signal with one of these methods:

* For binary log replay, use `--traces false`, `--metrics false`, or `--logs false`.
* For a live build, use the same options with `msbsl-otel logger`. The command adds `Traces=false`, `Metrics=false`, or `Logs=false` to the logger parameters.

You must enable at least one signal.
The span duration threshold applies only to traces. It does not filter [metrics](#metrics) or [logs](#logs).
When `--oltp-endpoint` is set, all enabled signals use that endpoint.

To inspect metrics and logs without spans, run `msbsl-otel build.binlog --console --traces false`.

### Span duration threshold

Large builds can contain many short spans. Set a minimum span duration, in milliseconds, to omit them:

* For binary log replay, use `msbsl-otel build.binlog --min-span-duration-ms 5`.
* For a live build, use `msbsl-otel logger --min-span-duration-ms 5`. The command adds `MinSpanDurationMs=5` to the logger parameters.

The value must be a non-negative number. The default is `0`, which exports all spans.
The exporter always exports the `MSBuild` span and failed evaluation, project, target, and task spans.
The children of an omitted span attach to the nearest exported ancestor.
Diagnostic events of an omitted span are not exported, unless the span failed.
A project span links to its evaluation span only when the exporter exports that evaluation span.

### Evaluation profiling

MSBuild records evaluation profiler data only when a logger or the command line requests it. Use one of these methods:

* For a live build, use `msbsl-otel logger --profile-evaluation`. The command adds the `ProfileEvaluation` logger parameter.
* For any build, run MSBuild with `-profileevaluation:<report file>`. MSBuild also writes a report file.

Profiling makes every evaluation slower. The setting applies to the whole build, so a binary log of the same build also contains the data.
The live logger and binary log replay add pass durations and the most expensive evaluation locations to each `MSBuild Project Evaluation` span.
Replay cannot add profiler data to a binary log that MSBuild recorded without profiling.

## Exported data

Live builds and binary log replay export traces, metrics, and logs from the `msbuild` instrumentation scope. All spans have the `Internal` kind.
The exporter adds optional attributes only when the build supplies the data.

### Traces

| Span | Data | Attributes |
|---|---|---|
| `MSBuild` | Build version and source binary log path | `msbuild.version`, `code.file.path` |
| `MSBuild` | Build-wide diagnostic counts | `msbuild.error.count`, `msbuild.warning.count` |
| `MSBuild` | CI task name (`MSBuild`) and result (`success` or `failure`) | `cicd.pipeline.task.name`, `cicd.pipeline.task.run.result` |
| `MSBuild Evaluation`, `MSBuild Execution` | Time from the first evaluation or project start to the last finish in that phase | No custom attributes |
| `MSBuild Project Evaluation` | Evaluation identity, worker node ID, and source path | `msbuild.evaluation.id`, `msbuild.node.id`, `msbuild.project.file.path`, `code.file.path` |
| `MSBuild Project Evaluation` | Inclusive evaluation pass time in seconds, when evaluation profiling is enabled. `<pass>` is `total`, `globbing`, `initial_properties`, `properties`, `item_definition_groups`, `items`, `lazy_items`, `using_tasks`, or `targets`. | `msbuild.evaluation.pass.<pass>.duration` |
| `MSBuild Project` | Evaluation identity, worker node ID, project path, requested targets, and result (`success` or `failure`) | `msbuild.evaluation.id`, `msbuild.node.id`, `msbuild.project.file.path`, `msbuild.project.targets`, `msbuild.project.result`, `code.file.path` |
| `MSBuild Project` | Allowlisted global properties: `Configuration`, `Platform`, `TargetFramework`, and `RuntimeIdentifier` | `msbuild.project.configuration`, `msbuild.project.platform`, `msbuild.project.target_framework`, `msbuild.project.runtime_identifier` |
| `MSBuild Target` | Name, worker node ID, source path, and result (`success`, `failure`, or `skip`) | `msbuild.target.name`, `msbuild.node.id`, `code.file.path`, `msbuild.target.result`, `msbuild.type` |
| `MSBuild Target` | Scheduling reason (`entry`, `depends_on`, `before_targets`, or `after_targets`) and triggering target, if available | `msbuild.target.build.reason`, `msbuild.target.parent.name` |
| `MSBuild Target` | Skip reason (`condition_false`, `outputs_up_to_date`, `previously_built_successfully`, `previously_built_unsuccessfully`, or `unknown`) | `msbuild.target.skip.reason` |
| `MSBuild Task` | Name, assembly, worker node ID, source location, and result (`success`, `failure`, or `skip`) | `msbuild.task.name`, `msbuild.task.assembly`, `msbuild.node.id`, `code.file.path`, `code.line.number`, `msbuild.task.result`, `msbuild.type` |
| `MSBuild Task` | Skip reason (`condition_false`), condition, and evaluated condition, when the log contains a task skip message | `msbuild.task.skip.reason`, `skiptask.condition`, `skiptask.condition.evaluation` |
| `MSBuild Task` (`Csc`) | Roslyn's total analyzer and source generator time, in seconds | `msbuild.compiler.analyzer.duration`, `msbuild.compiler.generator.duration` |
| `MSBuild Task` (`RestoreTask`) | NuGet restore concurrency, restored and no-op project counts, and whether all projects were up to date | `msbuild.restore.concurrency`, `msbuild.restore.project.count`, `msbuild.restore.no_op.count`, `msbuild.restore.up_to_date` |
| `MSBuild Task` (`RestoreTask`) | NuGet HTTP responses, HTTP cache hits, and total HTTP response time in seconds | `msbuild.restore.http.request.count`, `msbuild.restore.http.cache_hit.count`, `msbuild.restore.http.duration` |
| `MSBuild Import` | Imported path or skip information, plus source location | `msbuild.import.path`, `msbuild.import.skipped`, `noimport.condition`, `noimport.condition.evaluation`, `code.file.path`, `code.line.number`, `code.column.number`, `msbuild.type` |
| Failed build, project, target, or task | `Error` span status, error type, and MSBuild error code when available | `error.type`, `msbuild.error.code` |

Projects that an `MSBuild` task builds appear as child spans of that task.
An execution project span links to its matching project evaluation span when both are available. The link does not change the execution span's parent.
Worker node IDs show where work ran. The exporter does not report task yield or reacquire intervals because those are not recorded in the build log.

| Span event | Data | Event attributes |
|---|---|---|
| `msbuild.warning`, `msbuild.error` | MSBuild diagnostic on its nearest build, evaluation, project, target, or task span | `msbuild.diagnostic.code`, `msbuild.diagnostic.message`, `code.file.path`, `code.line.number`, `code.column.number` |
| `msbuild.compiler.analyzer`, `msbuild.compiler.generator` | Component time in seconds, reported at compiler completion. `upper_bound` is `true` for a value reported as less than the displayed time. | `msbuild.compiler.component.name`, `msbuild.compiler.component.assembly`, `msbuild.compiler.duration`, `msbuild.compiler.duration.upper_bound` |
| `msbuild.restore.project` | One NuGet project restore, reported when NuGet finishes the project. The duration is in seconds. `no_op` is `true` when the restore inputs did not change. | `code.file.path`, `msbuild.restore.duration`, `msbuild.restore.no_op` |
| `msbuild.evaluation.location` | One of up to 10 evaluation locations with the highest exclusive time, when evaluation profiling is enabled. Kind is `element`, `condition`, or `glob`. Times are in seconds. The description is limited to 256 characters. | `msbuild.evaluation.location.kind`, `msbuild.evaluation.pass`, `msbuild.evaluation.location.element`, `msbuild.evaluation.location.description`, `code.file.path`, `code.line.number`, `msbuild.evaluation.location.exclusive_duration`, `msbuild.evaluation.location.inclusive_duration`, `msbuild.evaluation.location.hits` |

Set `ReportAnalyzer=true` (for example, `-p:ReportAnalyzer=true`) to collect Roslyn timings. Replay can only export timings present in the binary log.
Analyzer time is cumulative and can exceed the compiler's wall-clock duration.
The exporter reads restore data from NuGet's English log messages. A localized NuGet does not produce restore attributes or events.
NuGet records HTTP responses only for requests that it does not serve from its HTTP cache. Concurrent requests can make the total HTTP time longer than the restore.
The exporter does not send arbitrary global properties. Review diagnostic messages, file paths, and skip conditions before exporting traces to a shared collector.

### Metrics

The exporter records one duration measurement per build, project evaluation, project build request, target, and executed task. Durations are elapsed time in seconds and include child work. Nested or parallel operations can overlap, so their durations do not add up to the build duration.

| Metric | Type and unit | Data | Attributes |
|---|---|---|---|
| `msbuild.build.duration` | Histogram, `s` | Total build duration | `msbuild.build.result` (`success` or `failure`) |
| `msbuild.evaluation.duration` | Histogram, `s` | Project evaluation duration | `msbuild.project.file.path` |
| `msbuild.project.duration` | Histogram, `s` | Project build request duration | `msbuild.project.file.path`, `msbuild.project.result` (`success` or `failure`) |
| `msbuild.target.duration` | Histogram, `s` | Target duration, including skipped targets | `msbuild.target.name`, `msbuild.target.result` (`success`, `failure`, or `skip`) |
| `msbuild.task.duration` | Histogram, `s` | Executed task duration. Tasks skipped because a condition was false do not contribute. | `msbuild.task.name`, `msbuild.task.result` (`success` or `failure`) |
| `msbuild.diagnostics` | Counter, `{diagnostic}` | Number of errors and warnings | `msbuild.diagnostic.severity` (`error` or `warning`), `msbuild.diagnostic.code` |

The counter increases by one for each diagnostic, even when the diagnostic also appears as a span event.
Metric timestamps reflect collection time, not the time of the original build.
Replaying the same binary log again records its measurements again.

### Logs

The exporter emits one OpenTelemetry log record per MSBuild error or warning. It does not emit ordinary MSBuild messages as log records.

| Event name | Event ID | Severity |
|---|---|---|
| `msbuild.error` | `1` | Error |
| `msbuild.warning` | `2` | Warning |

The record body contains the diagnostic message. The timestamp is the original MSBuild timestamp. If MSBuild did not record a timestamp, the exporter uses the start time of the associated build operation.

| Log attribute | Data |
|---|---|
| `msbuild.diagnostic.code` | MSBuild diagnostic code, for example `MSB4018` |
| `msbuild.diagnostic.message` | Diagnostic message |
| `msbuild.project.file.path` | Path to the project that reported the diagnostic |
| `code.file.path` | Path to the file named in the diagnostic |
| `code.line.number`, `code.column.number` | Source line and column |

When traces are enabled, each record includes the trace and span IDs of the operation that owns the diagnostic.
If the duration threshold omits that span, the record uses the nearest exported ancestor span.
Review diagnostic messages and file paths before exporting logs to a shared collector.

### Resource attributes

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
