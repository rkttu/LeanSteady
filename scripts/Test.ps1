#Requires -Version 7.2
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../.artifacts'),
    [string] $HostAssembly
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../Unkernel.Host.csproj'
if ($HostAssembly) {
    $arguments = @($HostAssembly, $OutputDirectory)
}
else {
    $arguments = @('run', '--project', $project, '--configuration', 'Release', '--', $OutputDirectory)
}

$lines = [System.Collections.Generic.List[string]]::new()
& dotnet @arguments 2>&1 | ForEach-Object {
    $line = $_.ToString()
    $lines.Add($line)
    Write-Output $line
}
$exitCode = $LASTEXITCODE
$log = $lines -join "`n"
$bootStages = @(
    '^\[host\] Preparing the guest boot environment\.'
    '^\[host\] Loading the WebAssembly kernel with Wasmtime\.'
    '^\[host\] Kernel loaded in [0-9.]+ s\.'
    '^\[host\] Initializing guest memory and devices\.'
    '^\[host\] Starting Linux\.'
    '^\[\s*[0-9.]+\] Linux version '
)
$bootSequence = '(?ms)' + ($bootStages -join '.*?')

if ($exitCode -ne 0 -or
    $log -notmatch $bootSequence -or
    $log -notmatch '(?m)^Linux 7\.3\.4\+\s*$' -or
    $log -notmatch '(?m)^aarch64\s*$' -or
    $log -notmatch '(?m)^WASMTIME_UNKERNEL_OK\s*$' -or
    $log -notmatch 'reboot: Power down' -or
    $log -notmatch 'Guest exit 0, [1-9]\d* task switches, [1-9]\d* resumed stacks') {
    throw "unkernel smoke test failed (host exit code $exitCode)."
}
