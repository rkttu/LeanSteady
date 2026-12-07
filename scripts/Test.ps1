#Requires -Version 7.2
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../.artifacts'),
    [string] $HostAssembly
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../UnkernelHost.csproj'
if ($HostAssembly) {
    $lines = & dotnet $HostAssembly $OutputDirectory 2>&1
}
else {
    $lines = & dotnet run --project $project --configuration Release -- $OutputDirectory 2>&1
}
$exitCode = $LASTEXITCODE
$lines | ForEach-Object { $_.ToString() }
$log = $lines -join "`n"

if ($exitCode -ne 0 -or
    $log -notmatch '(?m)^Linux 7\.3\.4\+\s*$' -or
    $log -notmatch '(?m)^aarch64\s*$' -or
    $log -notmatch '(?m)^WASMTIME_UNKERNEL_OK\s*$' -or
    $log -notmatch 'reboot: Power down' -or
    $log -notmatch 'Guest exit 0, [1-9]\d* task switches, [1-9]\d* resumed stacks') {
    throw "unkernel smoke test failed (host exit code $exitCode)."
}
