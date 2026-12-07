#Requires -Version 7.2
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../.artifacts'),
    [switch] $SkipPrepare
)

$ErrorActionPreference = 'Stop'
$output = New-Item -ItemType Directory -Path $OutputDirectory -Force
$verification = New-Item -ItemType Directory -Path (Join-Path $output.FullName 'verification') -Force
$build = Join-Path $verification.FullName 'build'
$project = Join-Path $PSScriptRoot '../Unkernel.Host.csproj'
$sdkDemo = Join-Path $PSScriptRoot '../samples/SdkDemo/SdkDemo.csproj'
$ptyTools = Join-Path $verification.FullName 'pty'
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source

function Invoke-Tool {
    param([string] $Executable, [string[]] $Arguments)

    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Executable exited with code $LASTEXITCODE."
    }
}

if (-not $SkipPrepare) {
    & (Join-Path $PSScriptRoot 'Prepare.ps1') -OutputDirectory $output.FullName
}

Invoke-Tool $dotnet @('restore', $project, '--artifacts-path', $build, '--locked-mode')
Invoke-Tool $dotnet @('build', $project, '--artifacts-path', $build, '-c', 'Release', '--no-restore')
$assembly = Join-Path $build 'bin/Unkernel.Host/release/Unkernel.Host.dll'

& (Join-Path $PSScriptRoot 'Test.ps1') -OutputDirectory $output.FullName -HostAssembly $assembly |
    Tee-Object -FilePath (Join-Path $verification.FullName 'boot.log')

if ($IsWindows) {
    New-Item -ItemType Directory -Path $ptyTools -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'verification/package.json'), (Join-Path $PSScriptRoot 'verification/package-lock.json') -Destination $ptyTools -Force
    Invoke-Tool 'npm.cmd' @('ci', '--prefix', $ptyTools, '--ignore-scripts', '--no-audit', '--no-fund')
}

Invoke-Tool 'node' @((Join-Path $PSScriptRoot 'verification/mounts.mjs'), $dotnet, $assembly, $output.FullName, $verification.FullName)

Invoke-Tool $dotnet @('restore', $sdkDemo, '--artifacts-path', $build, '--locked-mode')
Invoke-Tool $dotnet @('build', $sdkDemo, '--artifacts-path', $build, '-c', 'Release', '--no-restore')
$demoAssembly = Join-Path $build 'bin/SdkDemo/release/SdkDemo.dll'
Invoke-Tool $dotnet @($demoAssembly, $output.FullName) 2>&1 |
    Tee-Object -FilePath (Join-Path $verification.FullName 'sdk.log')

Write-Output "Verification passed. Logs are in $($verification.FullName)."
