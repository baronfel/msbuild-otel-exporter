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
$extractPath = Join-Path ([System.IO.Path]::GetTempPath()) "msbuild otel aot $([guid]::NewGuid())"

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

    $output = (& $executable $binlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "Native AOT harness failed with exit code $LASTEXITCODE.`n$output"
    }

    $spanNames = [regex]::Matches($output, '(?m)^Activity\.DisplayName:\s*(.+?)\s*$') |
        ForEach-Object { $_.Groups[1].Value }

    $requiredSpanNames = @('AotSmoke', 'Message: Native AOT binlog ingestion fixture')
    $missingSpanNames = $requiredSpanNames | Where-Object { $_ -notin $spanNames }
    if ($missingSpanNames.Count -gt 0) {
        throw "Native AOT ingestion emitted $($spanNames.Count) span(s), but was missing: $($missingSpanNames -join ', ').`nEmitted spans: $($spanNames -join ', ')`n$output"
    }

    if ($spanNames.Count -le 1) {
        throw "Native AOT ingestion emitted only $($spanNames.Count) span(s)."
    }

    Write-Host "Native AOT ingestion emitted $($spanNames.Count) spans, including the fixture target and task."

    $missingBinlog = Join-Path $extractPath 'missing.binlog'
    $output = (& $executable $missingBinlog --console 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 1 -or $output -notlike "*MSBuild binary log '$missingBinlog' does not exist.*") {
        throw "The tool did not report the missing binary log as an input error.`n$output"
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

    $fixture = Join-Path $PSScriptRoot 'fixture.proj'
    $liveBinlog = Join-Path $extractPath '1.binlog'
    $output = (& dotnet msbuild $fixture -t:AotSmoke -nr:false $consoleDeclaration "-bl:$liveBinlog" 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "MSBuild could not run with the bundled logger (exit code $LASTEXITCODE).`n$output"
    }

    $liveSpanNames = [regex]::Matches($output, '(?m)^Activity\.DisplayName:\s*(.+?)\s*$') |
        ForEach-Object { $_.Groups[1].Value }
    $missingSpanNames = (@('build') + $requiredSpanNames) | Where-Object { $_ -notin $liveSpanNames }
    if ($missingSpanNames.Count -gt 0) {
        throw "The live logger did not emit the expected spans: $($missingSpanNames -join ', ').`n$output"
    }

    Write-Host "The bundled logger exported the live build, target, and task spans."
}
finally {
    if (Test-Path -LiteralPath $extractPath) {
        Remove-Item -LiteralPath $extractPath -Recurse -Force
    }
}
