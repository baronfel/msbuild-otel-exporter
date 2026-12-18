[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackagePath,

    [Parameter(Mandatory)]
    [ValidateSet('linux-x64', 'linux-arm64', 'win-x64', 'win-arm64', 'osx-x64', 'osx-arm64')]
    [string] $RuntimeIdentifier,

    [string] $BinlogPath = (Join-Path $PSScriptRoot 'fixture.binlog')
)

$ErrorActionPreference = 'Stop'

# Console exporters write spans, log records, and metrics in one stream. Split the stream so that span checks do not read other records.
function Get-Spans($Output) {
    @(($Output -split '(?m)(?=^(?:Activity\.TraceId:|LogRecord\.Timestamp:|Resource associated with Metrics:|Metric Name:))') |
        Where-Object { $_ -match '^Activity\.TraceId:' })
}

function Assert-NestedTelemetry($Output) {
    $spans = Get-Spans $Output
    $projectSpans = @($spans | Where-Object { $_ -match '(?m)^Activity\.DisplayName:[ \t]+MSBuild Project[ \t]*\r?$' })
    $evaluationSpans = $spans | Where-Object { $_ -match '(?m)^Activity\.DisplayName:[ \t]+MSBuild Project Evaluation[ \t]*\r?$' }
    if ($projectSpans.Count -ne 2) {
        throw "Expected spans for the outer and nested projects, but found $($projectSpans.Count).`n$Output"
    }

    foreach ($project in $projectSpans) {
        if ($project -notmatch 'msbuild\.evaluation\.id:\s+(\d+)') {
            throw "Project span is missing its evaluation ID.`n$project"
        }
        $evaluationId = $Matches[1]
        $evaluation = $evaluationSpans | Where-Object { $_ -match "msbuild\.evaluation\.id:\s+$evaluationId\b" }
        $spanId = [regex]::Match($evaluation, 'Activity\.SpanId:\s+([0-9a-f]{16})').Groups[1].Value
        $traceId = [regex]::Match($evaluation, 'Activity\.TraceId:\s+([0-9a-f]{32})').Groups[1].Value
        if (!$spanId -or !$traceId -or $project -notmatch "Activity\.Links:\s+$traceId $spanId\b") {
            throw "Project span does not link to its evaluation span.`n$project"
        }
    }

    $skipped = $spans | Where-Object { $_ -match 'msbuild\.target\.name:\s+UpToDate\b' }
    foreach ($expected in @(
        'msbuild\.node\.id:\s+[1-9]\d*',
        'msbuild\.target\.skip\.reason:\s+outputs_up_to_date\b',
        'msbuild\.target\.result:\s+skip\b',
        'msbuild\.target\.build\.reason:\s+depends_on\b',
        'msbuild\.target\.parent\.name:\s+NestedInner\b'
    )) {
        if ($skipped -notmatch $expected) {
            throw "The skipped target is missing telemetry matching '$expected'.`n$Output"
        }
    }
}

function Assert-CompilerTelemetry($Output) {
    $compiler = (Get-Spans $Output) |
        Where-Object { $_ -match 'msbuild\.task\.name:\s+Csc\b' } |
        Select-Object -First 1
    foreach ($expected in @(
        'msbuild\.compiler\.analyzer\.duration:\s+\d',
        'msbuild\.compiler\.generator\.duration:\s+\d',
        'msbuild\.compiler\.analyzer \[',
        'msbuild\.compiler\.generator \[',
        'msbuild\.compiler\.component\.name:\s+System\.Text\.RegularExpressions\.Generator\.RegexGenerator\b'
    )) {
        if ($compiler -notmatch $expected) {
            throw "The compiler span is missing telemetry matching '$expected'.`n$Output"
        }
    }
}

function Assert-SignalTelemetry($Output) {
    $log = ($Output -split '(?m)(?=^(?:Activity\.TraceId:|LogRecord\.Timestamp:|Resource associated with Metrics:|Metric Name:))') |
        Where-Object { $_ -match '^LogRecord\.Timestamp:' } |
        Where-Object { $_ -match 'LogRecord\.EventName:\s+msbuild\.warning\b' } |
        Select-Object -First 1
    if (-not $log -or $log -notmatch 'msbuild\.diagnostic\.code:\s+MSB9998\b' -or $log -notmatch 'LogRecord\.Severity:\s+Warn\b') {
        throw "The warning was not exported as a log record.`n$Output"
    }
    if ($log -notmatch 'LogRecord\.SpanId:\s+(\S+)') {
        throw "The warning log record has no span ID.`n$Output"
    }
    $spanId = $Matches[1]
    $warningTask = (Get-Spans $Output) |
        Where-Object { $_ -match 'msbuild\.task\.name:\s+Warning\b' } |
        Select-Object -First 1
    if ($warningTask -notmatch "Activity\.SpanId:\s+$spanId\b") {
        throw "The warning log record does not correlate with the Warning task span.`n$Output"
    }
    foreach ($metric in 'msbuild.build.duration', 'msbuild.evaluation.duration', 'msbuild.project.duration', 'msbuild.target.duration', 'msbuild.task.duration', 'msbuild.diagnostics') {
        if ($Output -notmatch "Metric Name: $([regex]::Escape($metric)),") {
            throw "The output is missing the '$metric' metric.`n$Output"
        }
    }
}

function Assert-RestoreTelemetry($Output, $NoOp) {
    $restore = (Get-Spans $Output) |
        Where-Object { $_ -match 'msbuild\.task\.name:\s+RestoreTask\b' } |
        Select-Object -First 1
    $expectedPatterns = @(
        'msbuild\.restore\.project\.count:\s+1\b',
        'msbuild\.restore\.concurrency:\s+\d',
        'msbuild\.restore\.project \[',
        'code\.file\.path:\s+.*CompilerSmoke\.csproj',
        'msbuild\.restore\.duration:\s+\d',
        "msbuild\.restore\.no_op:\s+$NoOp\b"
    )
    if ($NoOp -eq 'true') {
        $expectedPatterns += 'msbuild\.restore\.up_to_date:\s+true\b'
    }
    foreach ($expected in $expectedPatterns) {
        if ($restore -notmatch $expected) {
            throw "The RestoreTask span is missing restore telemetry matching '$expected'.`n$Output"
        }
    }
}

function Assert-EvaluationProfile($Output) {
    $evaluation = (Get-Spans $Output) |
        Where-Object { $_ -match '(?m)^Activity\.DisplayName:[ \t]+MSBuild Project Evaluation[ \t]*\r?$' } |
        Select-Object -First 1
    foreach ($expected in @(
        'msbuild\.evaluation\.pass\.total\.duration:\s+\d',
        'msbuild\.evaluation\.pass\.targets\.duration:\s+\d',
        'msbuild\.evaluation\.location \[',
        'msbuild\.evaluation\.location\.kind:\s+element\b',
        'msbuild\.evaluation\.location\.exclusive_duration:\s+\d'
    )) {
        if ($evaluation -notmatch $expected) {
            throw "The evaluation span is missing profiler telemetry matching '$expected'.`n$Output"
        }
    }
}

function Assert-DiagnosticOwner($Output, $Kind, $TaskName, $Code) {
    $owners = @((Get-Spans $Output) |
        Where-Object { $_ -match "msbuild\.$Kind \[" -and $_ -match "msbuild\.diagnostic\.code:\s+$Code\b" })
    if ($owners.Count -ne 1 -or $owners[0] -notmatch "msbuild\.task\.name:\s+$TaskName\b") {
        throw "Expected one '$Kind' event for $Code on the '$TaskName' task span.`n$Output"
    }
}

$os = if ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
        [System.Runtime.InteropServices.OSPlatform]::Windows)) {
    'win'
}
elseif ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
        [System.Runtime.InteropServices.OSPlatform]::Linux)) {
    'linux'
}
elseif ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
        [System.Runtime.InteropServices.OSPlatform]::OSX)) {
    'osx'
}
else {
    throw 'Unsupported operating system.'
}

$architecture = switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
    ([System.Runtime.InteropServices.Architecture]::X64) { 'x64' }
    ([System.Runtime.InteropServices.Architecture]::Arm64) { 'arm64' }
    default { throw "Unsupported host architecture: $_" }
}

$hostRuntimeIdentifier = "$os-$architecture"
if ($RuntimeIdentifier -ne $hostRuntimeIdentifier) {
    throw "Cannot run $RuntimeIdentifier on the $hostRuntimeIdentifier host."
}

$package = (Resolve-Path $PackagePath).Path
$binlog = (Resolve-Path $BinlogPath).Path
$tempPath = [System.IO.Path]::GetTempPath()
if ($IsMacOS) {
    # The native app resolves /var to /private/var when locating its bundled logger.
    $physicalTempPath = & /bin/sh -c 'cd -P "$1" && pwd -P' sh $tempPath
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($physicalTempPath)) {
        throw "Could not resolve the macOS temporary directory '$tempPath'."
    }
    $tempPath = $physicalTempPath
}
$extractPath = Join-Path $tempPath "msbuild otel aot $([guid]::NewGuid())"
$testPassed = $false

try {
    [System.IO.Compression.ZipFile]::ExtractToDirectory($package, $extractPath)

    $executableName = if ($os -eq 'win') {
        'msbuild.otel.harness.exe'
    }
    else {
        'msbuild.otel.harness'
    }

    $executable = Join-Path $extractPath "tools/any/$RuntimeIdentifier/$executableName"
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
        throw "Native executable was not found in package: $executable"
    }

    if ($os -ne 'win') {
        & chmod +x $executable
        if ($LASTEXITCODE -ne 0) {
            throw "chmod failed with exit code $LASTEXITCODE."
        }
    }

    $traceId = '4bf92f3577b34da6a3ce929d0e0e4736'
    $parentSpanId = '00f067aa0ba902b7'
    $previousTraceparent = [Environment]::GetEnvironmentVariable('TRACEPARENT', 'Process')
    $previousTracestate = [Environment]::GetEnvironmentVariable('TRACESTATE', 'Process')
    $previousExplicitTraceparent = [Environment]::GetEnvironmentVariable('MSBUILD_OTEL_TRACEPARENT', 'Process')
    $previousExplicitTracestate = [Environment]::GetEnvironmentVariable('MSBUILD_OTEL_TRACESTATE', 'Process')
    [Environment]::SetEnvironmentVariable('TRACEPARENT', "00-$traceId-$parentSpanId-01", 'Process')
    [Environment]::SetEnvironmentVariable('TRACESTATE', '', 'Process')
    [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACEPARENT', "00-$traceId-$parentSpanId-01", 'Process')
    [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACESTATE', '', 'Process')

    try {
        $output = (& $executable $binlog --console 2>&1 | Out-String)
        $replayExitCode = $LASTEXITCODE
    }
    finally {
        [Environment]::SetEnvironmentVariable('TRACEPARENT', $previousTraceparent, 'Process')
        [Environment]::SetEnvironmentVariable('TRACESTATE', $previousTracestate, 'Process')
        [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACEPARENT', $previousExplicitTraceparent, 'Process')
        [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACESTATE', $previousExplicitTracestate, 'Process')
    }

    if ($replayExitCode -ne 0) {
        throw "Native AOT harness failed with exit code $replayExitCode.`n$output"
    }

    $spanNames = [regex]::Matches($output, '(?m)^Activity\.DisplayName:\s*(.+?)\s*$') |
        ForEach-Object { $_.Groups[1].Value }

    $requiredSpanNames = @('MSBuild Target', 'MSBuild Task')
    $missingSpanNames = $requiredSpanNames | Where-Object { $_ -notin $spanNames }
    if ($missingSpanNames.Count -gt 0) {
        throw "Native AOT ingestion emitted $($spanNames.Count) span(s), but was missing: $($missingSpanNames -join ', ').`nEmitted spans: $($spanNames -join ', ')`n$output"
    }

    if ($spanNames.Count -le 1) {
        throw "Native AOT ingestion emitted only $($spanNames.Count) span(s)."
    }

    foreach ($expected in @(
        'Activity.DisplayName:        MSBuild',
        "Activity.TraceId:            $traceId",
        "Activity.ParentSpanId:       $parentSpanId",
        'Activity.Kind:               Internal'
    )) {
        if ($output -notlike "*$expected*") {
            throw "Binlog replay output was missing expected trace data '$expected'.`n$output"
        }
    }

    if ($output -match 'Activity\.StatusCode:\s+Ok') {
        throw "Successful spans must leave status unset.`n$output"
    }

    $azureEnvironment = @{
        TRACEPARENT = ''
        TRACESTATE = ''
        MSBUILD_OTEL_TRACEPARENT = ''
        MSBUILD_OTEL_TRACESTATE = ''
        GITHUB_ACTIONS = ''
        TF_BUILD = 'True'
        BUILD_DEFINITIONNAME = 'Azure smoke test'
        BUILD_BUILDID = '228'
        BUILD_BUILDURI = 'https://dev.azure.com/contoso/project/_build/results?buildId=228'
        AGENT_ID = '42'
        AGENT_NAME = 'Azure smoke runner'
        BUILD_REPOSITORY_URI = 'https://dev.azure.com/contoso/project/_git/repo.git'
        BUILD_SOURCEVERSION = '9d59409acf479dfa0df1aa568182e43e43df8bbe'
        BUILD_SOURCEBRANCH = 'refs/heads/main'
    }
    $azureOriginalEnvironment = @{}
    foreach ($name in $azureEnvironment.Keys) {
        $azureOriginalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $azureEnvironment[$name], 'Process')
    }

    try {
        $azureOutput = (& $executable $binlog --console 2>&1 | Out-String)
        $azureExitCode = $LASTEXITCODE
    }
    finally {
        foreach ($name in $azureEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $azureOriginalEnvironment[$name], 'Process')
        }
    }

    if ($azureExitCode -ne 0) {
        throw "Azure Pipelines context replay failed with exit code $azureExitCode.`n$azureOutput"
    }

    foreach ($expected in @(
        'cicd.pipeline.name: Azure smoke test',
        'cicd.pipeline.run.id: 228',
        'cicd.pipeline.run.url.full: https://dev.azure.com/contoso/project/_build/results?buildId=228',
        'cicd.worker.id: 42',
        'cicd.worker.name: Azure smoke runner',
        'vcs.repository.url.full: https://dev.azure.com/contoso/project/_git/repo',
        'vcs.ref.head.revision: 9d59409acf479dfa0df1aa568182e43e43df8bbe',
        'vcs.ref.head.name: main',
        'vcs.ref.type: branch'
    )) {
        if ($azureOutput -notlike "*$expected*") {
            throw "Azure Pipelines context was missing expected resource attribute '$expected'.`n$azureOutput"
        }
    }

    Write-Host "Native AOT ingestion emitted $($spanNames.Count) spans, including the fixture target and task."

    $previousTraceparent = [Environment]::GetEnvironmentVariable('TRACEPARENT', 'Process')
    $previousTracestate = [Environment]::GetEnvironmentVariable('TRACESTATE', 'Process')
    $previousExplicitTraceparent = [Environment]::GetEnvironmentVariable('MSBUILD_OTEL_TRACEPARENT', 'Process')
    $previousExplicitTracestate = [Environment]::GetEnvironmentVariable('MSBUILD_OTEL_TRACESTATE', 'Process')
    [Environment]::SetEnvironmentVariable('TRACEPARENT', 'invalid-trace-context', 'Process')
    [Environment]::SetEnvironmentVariable('TRACESTATE', '', 'Process')
    [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACEPARENT', $null, 'Process')
    [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACESTATE', $null, 'Process')
    try {
        $output = (& $executable $binlog --console 2>&1 | Out-String)
        $invalidContextExitCode = $LASTEXITCODE
    }
    finally {
        [Environment]::SetEnvironmentVariable('TRACEPARENT', $previousTraceparent, 'Process')
        [Environment]::SetEnvironmentVariable('TRACESTATE', $previousTracestate, 'Process')
        [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACEPARENT', $previousExplicitTraceparent, 'Process')
        [Environment]::SetEnvironmentVariable('MSBUILD_OTEL_TRACESTATE', $previousExplicitTracestate, 'Process')
    }

    if ($invalidContextExitCode -ne 2 -or $output -notlike '*TRACEPARENT is not a valid W3C traceparent.*') {
        throw "The tool did not report invalid trace context as an input error.`n$output"
    }

    $missingBinlog = Join-Path $extractPath 'missing.binlog'
    $output = (& $executable $missingBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 1 -or $output -notlike "*MSBuild binary log '$missingBinlog' does not exist.*") {
        throw "The tool did not report the missing binary log as an input error.`n$output"
    }

    $truncatedBinlog = Join-Path $extractPath 'truncated.binlog'
    $bytes = [System.IO.File]::ReadAllBytes($binlog)
    [System.IO.File]::WriteAllBytes($truncatedBinlog, $bytes[0..([int]($bytes.Length / 2) - 1)])
    $output = (& $executable $truncatedBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 1 -or $output -notlike '*Could not read MSBuild binary log*' -or
        $output -match '(?m)^Activity\.TraceId:') {
        throw "The replay reader did not reject the truncated binary log before exporting.`n$output"
    }

    $assemblyPath = Join-Path (Split-Path $executable) 'logger/msbuild.otel.dll'
    $expectedDeclaration = "-logger:msbuild.otel.LiveLogger,$assemblyPath"
    $declaration = & $executable logger
    if ($LASTEXITCODE -ne 0 -or "$declaration" -cne $expectedDeclaration) {
        throw "The tool did not print the expected MSBuild logger argument: $declaration"
    }

    $consoleDeclaration = & $executable logger --console
    if ($LASTEXITCODE -ne 0 -or "$consoleDeclaration" -cne "$expectedDeclaration;console") {
        throw "The tool did not print the expected console logger argument: $consoleDeclaration"
    }

    $thresholdDeclaration = & $executable logger --console --min-span-duration-ms 2.5
    if ($LASTEXITCODE -ne 0 -or "$thresholdDeclaration" -cne "$expectedDeclaration;console;MinSpanDurationMs=2.5") {
        throw "The tool did not print the expected logger argument with a duration threshold: $thresholdDeclaration"
    }

    $signalDeclaration = & $executable logger --console --traces false --logs false
    if ($LASTEXITCODE -ne 0 -or "$signalDeclaration" -cne "$expectedDeclaration;console;Traces=false;Logs=false") {
        throw "The tool did not print the expected logger argument with disabled signals: $signalDeclaration"
    }

    $output = (& $executable $binlog --traces false --metrics false --logs false 2>&1 | Out-String)
    if ($LASTEXITCODE -eq 0 -or $output -notlike '*Enable at least one signal*') {
        throw "The tool accepted a request that disables every signal.`n$output"
    }

    $metricsOnlyOutput = (& $executable $binlog --console --traces false --logs false 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0 -or $metricsOnlyOutput -match '(?m)^(Activity|LogRecord)\.' -or
        $metricsOnlyOutput -notmatch 'Metric Name: msbuild\.task\.duration\b') {
        throw "Replay with only metrics enabled did not export only metrics.`n$metricsOnlyOutput"
    }

    $output = (& $executable $binlog --console --min-span-duration-ms -1 2>&1 | Out-String)
    if ($LASTEXITCODE -eq 0 -or $output -notlike '*must be a non-negative number of milliseconds*') {
        throw "The tool accepted a negative duration threshold.`n$output"
    }

    $filteredOutput = (& $executable $binlog --console --min-span-duration-ms 1e9 2>&1 | Out-String)
    $filteredSpanNames = @([regex]::Matches($filteredOutput, '(?m)^Activity\.DisplayName:\s*(.+?)\s*$') |
        ForEach-Object { $_.Groups[1].Value })
    if ($LASTEXITCODE -ne 0 -or ($filteredSpanNames -join ',') -cne 'MSBuild') {
        throw "A duration threshold above the build duration must export only the build span.`n$filteredOutput"
    }

    $fixture = Join-Path $PSScriptRoot 'fixture.proj'
    $liveBinlog = Join-Path $extractPath '13.binlog'
    $environment = @{
        TRACEPARENT = "00-$traceId-$parentSpanId-01"
        TRACESTATE = ''
        MSBUILD_OTEL_TRACEPARENT = "00-$traceId-$parentSpanId-01"
        MSBUILD_OTEL_TRACESTATE = ''
        GITHUB_ACTIONS = 'true'
        GITHUB_WORKFLOW = 'OpenTelemetry smoke test'
        GITHUB_RUN_ID = '9753949763'
        GITHUB_RUN_ATTEMPT = '2'
        GITHUB_SERVER_URL = 'https://github.com'
        GITHUB_REPOSITORY = 'opentelemetry/semantic-conventions'
        GITHUB_SHA = '9d59409acf479dfa0df1aa568182e43e43df8bbe'
        GITHUB_REF_NAME = 'main'
        GITHUB_REF_TYPE = 'branch'
        RUNNER_ID = '42'
        RUNNER_NAME = 'Smoke runner'
    }
    $originalEnvironment = @{}
    foreach ($name in $environment.Keys) {
        $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process')
    }

    try {
        $output = (& dotnet msbuild $fixture -t:AotSmoke -nr:false $consoleDeclaration "-bl:$liveBinlog" 2>&1 | Out-String)
    }
    finally {
        foreach ($name in $environment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $originalEnvironment[$name], 'Process')
        }
    }

    if ($LASTEXITCODE -ne 0) {
        throw "MSBuild could not run with the bundled logger (exit code $LASTEXITCODE).`n$output"
    }

    $liveSpanNames = [regex]::Matches($output, '(?m)^Activity\.DisplayName:\s*(.+?)\s*$') |
        ForEach-Object { $_.Groups[1].Value }
    $missingSpanNames = (@('MSBuild') + $requiredSpanNames) | Where-Object { $_ -notin $liveSpanNames }
    if ($missingSpanNames.Count -gt 0) {
        throw "The live logger did not emit the expected spans: $($missingSpanNames -join ', ').`n$output"
    }

    foreach ($expected in @(
        "Activity.TraceId:            $traceId",
        "Activity.ParentSpanId:       $parentSpanId",
        'cicd.pipeline.name: OpenTelemetry smoke test',
        'cicd.pipeline.run.id: 9753949763/2',
        'vcs.repository.url.full: https://github.com/opentelemetry/semantic-conventions',
        "vcs.ref.head.revision: $($environment.GITHUB_SHA)",
        'vcs.ref.head.name: main',
        'vcs.ref.type: branch',
        'code.file.path:',
        'msbuild.task.name: Message',
        'Activity.Kind:               Internal'
    )) {
        if ($output -notlike "*$expected*") {
            throw "The live logger output was missing expected OpenTelemetry context '$expected'.`n$output"
        }
    }

    $failedBinlog = Join-Path $extractPath '14.binlog'
    $previousGithubActions = [Environment]::GetEnvironmentVariable('GITHUB_ACTIONS', 'Process')
    [Environment]::SetEnvironmentVariable('GITHUB_ACTIONS', 'true', 'Process')
    try {
        $failureOutput = (& dotnet msbuild $fixture -t:FailingTask -nr:false $consoleDeclaration "-bl:$failedBinlog" 2>&1 | Out-String)
        $failureExitCode = $LASTEXITCODE
    }
    finally {
        [Environment]::SetEnvironmentVariable('GITHUB_ACTIONS', $previousGithubActions, 'Process')
    }

    if ($failureExitCode -eq 0) {
        throw "The failing fixture unexpectedly succeeded.`n$failureOutput"
    }

    foreach ($expected in @(
        'Activity\.DisplayName:\s+MSBuild\b',
        'StatusCode:\s+Error\b',
        'error\.type:\s+MSB9999\b',
        'msbuild\.error\.code:\s+MSB9999\b',
        'msbuild\.target\.result:\s+failure\b',
        'Activity\.DisplayName:\s+MSBuild Task\b',
        'cicd\.pipeline\.task\.run\.result:\s+failure\b',
        'msbuild\.error \[',
        'msbuild\.error\.count:\s+1\b'
    )) {
        if ($failureOutput -notmatch $expected) {
            throw "The failed build output was missing expected error telemetry matching '$expected'.`n$failureOutput"
        }
    }
    Assert-DiagnosticOwner $failureOutput 'error' 'Error' 'MSB9999'
    $replayedFailureOutput = (& $executable $failedBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "Failed fixture replay failed with exit code $LASTEXITCODE.`n$replayedFailureOutput"
    }
    Assert-DiagnosticOwner $replayedFailureOutput 'error' 'Error' 'MSB9999'

    $thresholdFailureOutput = (& dotnet msbuild $fixture -t:FailingTask -nr:false "$consoleDeclaration;MinSpanDurationMs=1e9;Metrics=false;Logs=false" 2>&1 | Out-String)
    $thresholdSpans = @(Get-Spans $thresholdFailureOutput |
        Where-Object { $_ -match '(?m)^Activity\.DisplayName:' })
    $failedTask = @($thresholdSpans | Where-Object { $_ -match 'msbuild\.task\.name:\s+Error\b' })
    if ($thresholdSpans.Count -ne 4 -or $failedTask.Count -ne 1 -or $failedTask[0] -notmatch 'StatusCode:\s+Error\b' -or
        $thresholdFailureOutput -match 'DisplayName:\s+MSBuild (Project )?Evaluation\b' -or
        $thresholdFailureOutput -match '(?m)^(LogRecord\.|Metric Name:)') {
        throw "A duration threshold must keep only the build span and failed project, target, and task spans.`n$thresholdFailureOutput"
    }

    $profiledBinlog = Join-Path $extractPath '17.binlog'
    $profileDeclaration = & $executable logger --console --profile-evaluation
    if ($LASTEXITCODE -ne 0 -or "$profileDeclaration" -cne "$expectedDeclaration;console;ProfileEvaluation") {
        throw "The tool did not print the expected evaluation profiling logger argument: $profileDeclaration"
    }
    $profiledOutput = (& dotnet msbuild $fixture -t:AotSmoke -nr:false $profileDeclaration "-bl:$profiledBinlog" 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "The profiled fixture failed with exit code $LASTEXITCODE.`n$profiledOutput"
    }
    Assert-EvaluationProfile $profiledOutput

    $replayedProfiledOutput = (& $executable $profiledBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "Profiled fixture replay failed with exit code $LASTEXITCODE.`n$replayedProfiledOutput"
    }
    Assert-EvaluationProfile $replayedProfiledOutput

    $nestedBinlog = Join-Path $extractPath '15.binlog'
    $nestedOutput = (& dotnet msbuild $fixture -t:NestedSmoke -m:2 -nr:false $consoleDeclaration "-bl:$nestedBinlog" 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "The nested fixture failed with exit code $LASTEXITCODE.`n$nestedOutput"
    }

    Assert-NestedTelemetry $nestedOutput

    foreach ($expected in @(
        'msbuild\.project\.targets:\s+NestedInner\b',
        'msbuild\.project\.configuration:\s+Release\b',
        'msbuild\.project\.target_framework:\s+net11\.0\b',
        'msbuild\.warning \[',
        'msbuild\.diagnostic\.code:\s+MSB9998\b',
        'msbuild\.diagnostic\.message:\s+Intentional logger warning fixture',
        'msbuild\.warning\.count:\s+1\b'
    )) {
        if ($nestedOutput -notmatch $expected) {
            throw "The nested build output was missing expected telemetry matching '$expected'.`n$nestedOutput"
        }
    }

    Assert-DiagnosticOwner $nestedOutput 'warning' 'Warning' 'MSB9998'
    Assert-SignalTelemetry $nestedOutput
    $replayedNestedOutput = (& $executable $nestedBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "Nested fixture replay failed with exit code $LASTEXITCODE.`n$replayedNestedOutput"
    }
    Assert-NestedTelemetry $replayedNestedOutput
    Assert-DiagnosticOwner $replayedNestedOutput 'warning' 'Warning' 'MSB9998'
    Assert-SignalTelemetry $replayedNestedOutput

    $compilerFixture = Join-Path $extractPath 'CompilerSmoke.csproj'
    Copy-Item (Join-Path $PSScriptRoot 'CompilerSmoke.csproj'), (Join-Path $PSScriptRoot 'CompilerSmoke.cs') -Destination $extractPath
    $compilerBinlog = Join-Path $extractPath '16.binlog'
    $compilerOutput = (& dotnet build $compilerFixture -p:UseSharedCompilation=false -nr:false --tl:off $consoleDeclaration "-bl:$compilerBinlog" 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "Compiler fixture failed with exit code $LASTEXITCODE.`n$compilerOutput"
    }
    Assert-CompilerTelemetry $compilerOutput

    $replayedCompilerOutput = (& $executable $compilerBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "Compiler fixture replay failed with exit code $LASTEXITCODE.`n$replayedCompilerOutput"
    }
    Assert-CompilerTelemetry $replayedCompilerOutput
    Assert-RestoreTelemetry $compilerOutput 'false'
    Assert-RestoreTelemetry $replayedCompilerOutput 'false'

    $restoreBinlog = Join-Path $extractPath '18.binlog'
    $restoreOutput = (& dotnet restore $compilerFixture -nr:false --tl:off $consoleDeclaration "-bl:$restoreBinlog" 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "No-op restore failed with exit code $LASTEXITCODE.`n$restoreOutput"
    }
    Assert-RestoreTelemetry $restoreOutput 'true'

    $replayedRestoreOutput = (& $executable $restoreBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "No-op restore replay failed with exit code $LASTEXITCODE.`n$replayedRestoreOutput"
    }
    Assert-RestoreTelemetry $replayedRestoreOutput 'true'

    Write-Host "Live and replay exports include linked project evaluations, incremental target reasons, compiler timings, and restore results."
    $testPassed = $true
}
finally {
    if ($testPassed -and (Test-Path -LiteralPath $extractPath)) {
        Remove-Item -LiteralPath $extractPath -Recurse -Force
    }
    elseif (Test-Path -LiteralPath $extractPath) {
        Write-Warning "Smoke test artifacts were preserved at '$extractPath'."
    }
}
