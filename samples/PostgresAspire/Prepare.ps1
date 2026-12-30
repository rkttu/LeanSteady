param([string]$Artifacts = (Join-Path $PSScriptRoot '../../.artifacts/postgres-aspire'))
$ErrorActionPreference = 'Stop'
if (![OperatingSystem]::IsWindows() -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Use PowerShell 7 on Windows x64.'
}
$path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Artifacts)
dotnet run --project (Join-Path $PSScriptRoot 'PostgresGuest/PostgresGuest.csproj') -c Release -- --prepare $path
if ($LASTEXITCODE -ne 0) { throw "PostgreSQL preparation failed (exit $LASTEXITCODE)." }
