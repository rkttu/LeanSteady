#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PackageDirectory,
    [Parameter(Mandatory)] [ValidatePattern('^[a-fA-F0-9]{64}$')] [string] $ExpectedSha256,
    [Parameter(Mandatory)] [ValidateSet('win-x64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')] [string] $ExpectedRid,
    [Parameter(Mandatory)] [string] $EvidenceDirectory,
    [ValidatePattern('^10\.0\.\d+$')] [string] $DotNetSdkVersion,
    [ValidateRange(10, 1800)] [int] $StartupTimeoutSeconds = 420
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
$packages = @(Get-ChildItem -LiteralPath $feed -File -Filter '*.nupkg')
if ($packages.Count -ne 1) { throw 'The package artifact must contain exactly one nupkg.' }
$checksums = @(Get-Content -LiteralPath (Join-Path $feed 'SHA256SUMS'))
if ($checksums.Count -ne 1 -or $checksums[0] -notmatch '^([a-fA-F0-9]{64})  (LeanSteady\.Aspire\.[^/\\]+\.nupkg)$' -or
    $Matches[2] -cne $packages[0].Name) {
    throw 'SHA256SUMS must identify exactly the package in the artifact.'
}
if ($Matches[1] -ne $ExpectedSha256) { throw 'SHA256SUMS does not match the SHA-256 recorded by the pack job.' }
$hostPrefix = if ($IsWindows) { 'win' } elseif ($IsLinux) { 'linux' } elseif ($IsMacOS) { 'osx' }
$hostArchitecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ("$hostPrefix-$hostArchitecture" -ne $ExpectedRid) { throw "Expected a native $ExpectedRid runner." }

$verify = Join-Path $PSScriptRoot '../../samples/LeanSteadyAspire/Verify.ps1'
$temporary = [IO.Directory]::CreateTempSubdirectory('leansteady-aspire-ci-').FullName
try {
    $work = Join-Path $temporary 'verification'
    $parameters = @{
        Feed = $feed
        ExpectedPackageSha256 = $expectedSha256
        WorkDirectory = $work
        CacheDirectory = Join-Path $temporary 'empty guest cache'
        Mode = 'both'
        StartupTimeoutSeconds = $StartupTimeoutSeconds
    }
    if ($DotNetSdkVersion) { $parameters.DotNetSdkVersion = $DotNetSdkVersion }
    & $verify @parameters

    $reportPath = Join-Path $work 'verification.json'
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if ($report.AssetSource -ne 'release asset download' -or !$report.CacheInitiallyEmpty -or
        !$report.NodeAndNpmAbsentFromPath -or $report.RestoredPackageSha256 -ne $expectedSha256 -or
        $report.Scenarios.Count -ne 2 -or $report.Scenarios[0].Scenario -ne 'both-cold' -or
        $report.Scenarios[1].Scenario -ne 'both-restart') {
        throw 'The verifier did not complete both required scenarios with the pinned package and public assets.'
    }
    foreach ($scenario in $report.Scenarios) {
        if ($scenario.RunnerRid -ne $ExpectedRid -or
            $scenario.AppHost.OsArchitecture -ne $hostArchitecture -or
            $scenario.AppHost.ProcessArchitecture -ne $hostArchitecture) {
            throw ("The {0} AppHost (RID {1}, OS {2}, process {3}) used runner {4}. Expected native {5}." -f
                $scenario.Scenario, $scenario.AppHost.Rid, $scenario.AppHost.OsArchitecture,
                $scenario.AppHost.ProcessArchitecture, $scenario.RunnerRid, $ExpectedRid)
        }
    }
    foreach ($asset in 'kernel', 'redis', 'postgres') {
        if (@($report.Scenarios[0].AssetPreparation -clike "Prepared asset ${asset}: GitHub download,*").Count -ne 1) {
            throw "The cold start did not record one public download for $asset."
        }
        if (@($report.Scenarios[1].AssetPreparation -clike "Prepared asset ${asset}: reused verified files *").Count -lt 1) {
            throw "The restart did not record a cache hit for $asset."
        }
    }
    if (@($report.Scenarios[1].AssetPreparation -clike '*GitHub download,*').Count) {
        throw 'The restart downloaded assets instead of using the prepared files.'
    }

    [void][IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidenceDirectory))
    Copy-Item -LiteralPath $reportPath -Destination (Join-Path $EvidenceDirectory 'verification.json')
    Write-Host "Verified $ExpectedRid with SHA-256 $expectedSha256."
}
finally {
    [IO.Directory]::Delete($temporary, $true)
}
