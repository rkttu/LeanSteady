#Requires -Version 7.2
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../.artifacts'),
    [string] $BundlePath
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../Unkernel.Host.csproj'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$build = Join-Path $output 'preparation/build'
$arguments = @('run', '--project', $project, '--configuration', 'Release', '--artifacts-path', $build,
    '--property:RestoreLockedMode=true', '--', '--prepare', $output)
if ($BundlePath) {
    $arguments += $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BundlePath)
}

& dotnet @arguments
if ($LASTEXITCODE -ne 0) {
    throw "Bundle preparation exited with code $LASTEXITCODE."
}
