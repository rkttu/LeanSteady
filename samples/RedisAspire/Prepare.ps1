param(
    [string]$Artifacts = (Join-Path $PSScriptRoot '../../.artifacts/redis-aspire-prepared')
)

$ErrorActionPreference = 'Stop'
if (![OperatingSystem]::IsWindows() -or [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Use PowerShell 7 on Windows x64 for this sample.'
}

$artifactPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Artifacts)
$project = Join-Path $PSScriptRoot 'RedisGuest/RedisGuest.csproj'
$stage = [IO.Directory]::CreateTempSubdirectory('leansteady-redis-publish-').FullName
try {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    # Keep this sample's RID-specific restore from rewriting the SDK's portable lock file.
    dotnet publish $project -c Release -r win-x64 --self-contained false -o $stage `
        -p:RestorePackagesWithLockFile=false -p:NuGetLockFilePath=redis-sample.packages.lock.json
    if ($LASTEXITCODE -ne 0) { throw "RedisGuest publish failed (exit $LASTEXITCODE)." }
    Write-Host ('RedisGuest Release publish: {0:F3} s.' -f $timer.Elapsed.TotalSeconds)
    & (Join-Path $stage 'RedisGuest.exe') --prepare $artifactPath
    if ($LASTEXITCODE -ne 0) { throw "Redis guest preparation failed (exit $LASTEXITCODE)." }
} finally {
    [IO.Directory]::Delete($stage, $true)
}
