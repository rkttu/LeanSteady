#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Feed,
    [ValidatePattern('^[0-9a-fA-F]{64}$')] [string] $ExpectedPackageSha256,
    [string] $WorkDirectory,
    [string] $CacheDirectory,
    [string] $AssetDirectory,
    [ValidatePattern('^10\.0\.\d+$')] [string] $DotNetSdkVersion,
    [ValidateSet('all', 'both', 'redis', 'postgres')] [string] $Mode = 'all',
    [ValidateRange(10, 1800)] [int] $StartupTimeoutSeconds = 300
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -and !$IsLinux -and !$IsMacOS) { throw 'Run this verification on Windows, Linux or macOS.' }
if ($IsWindows) {
    $netstat = (Get-Command netstat -CommandType Application | Select-Object -First 1).Source
}
else {
    # A runner can have Node.js and these tools in the same system directory.
    $lsof = (Get-Command lsof -CommandType Application | Select-Object -First 1).Source
    $envCommand = (Get-Command env -CommandType Application | Select-Object -First 1).Source
    $psCommand = (Get-Command ps -CommandType Application | Select-Object -First 1).Source
}
$originalPath = $env:PATH
$nodeCommands = @('node', 'node.exe', 'node.cmd', 'npm', 'npm.exe', 'npm.cmd', 'npm.ps1')
$nodeDirectories = @($nodeCommands | ForEach-Object {
    Get-Command $_ -CommandType Application,ExternalScript -All -ErrorAction SilentlyContinue |
        ForEach-Object { Split-Path -Parent $_.Source }
})
$consumerPath = ($originalPath -split [IO.Path]::PathSeparator | Where-Object {
    $_ -and $_.TrimEnd('\', '/') -notin $nodeDirectories
}) -join [IO.Path]::PathSeparator
if ($AssetDirectory) { $AssetDirectory = (Resolve-Path -LiteralPath $AssetDirectory).Path }

$Feed = (Resolve-Path -LiteralPath $Feed).Path
$sampleProject = Join-Path $PSScriptRoot 'AppHost/AppHost.csproj'
$packageReference = Select-Xml -LiteralPath $sampleProject -XPath '//PackageReference[@Include="LeanSteady.Aspire"]'
if ($packageReference.Node.Version -notmatch '^\[([^\[\],]+)\]$') { throw 'Pin one exact LeanSteady.Aspire version in AppHost.csproj.' }
$packageVersion = $Matches[1]
$packageFile = "LeanSteady.Aspire.$packageVersion.nupkg"
$feedPackages = @(Get-ChildItem -LiteralPath $Feed -File -Recurse -Filter $packageFile)
if ($feedPackages.Count -ne 1) { throw "The local feed must contain one $packageFile. Found $($feedPackages.Count)." }
$feedPackageHash = (Get-FileHash -LiteralPath $feedPackages[0].FullName -Algorithm SHA256).Hash
if ($ExpectedPackageSha256 -and $feedPackageHash -ne $ExpectedPackageSha256) {
    throw "$packageFile does not match the expected SHA-256. Found $feedPackageHash."
}

if (!$WorkDirectory) {
    $WorkDirectory = Join-Path ([IO.Path]::GetTempPath()) "LeanSteady Aspire verify $([Guid]::NewGuid().ToString('N'))"
}
$WorkDirectory = [IO.Path]::GetFullPath($WorkDirectory)
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$relative = [IO.Path]::GetRelativePath($repository, $WorkDirectory)
if ((Test-Path -LiteralPath (Join-Path $repository 'src/LeanSteady.slnx')) -and
    ![IO.Path]::IsPathRooted($relative) -and $relative -ne '..' -and
    !$relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar)) {
    throw 'Use a verification directory outside the LeanSteady repository.'
}
if (Test-Path -LiteralPath $WorkDirectory) { throw "Verification directory already exists: $WorkDirectory" }
New-Item -ItemType Directory -Path $WorkDirectory | Out-Null

$consumer = Join-Path $WorkDirectory 'Consumer'
$packages = Join-Path $WorkDirectory 'packages'
$cache = if ($CacheDirectory) { [IO.Path]::GetFullPath($CacheDirectory) } else { Join-Path $WorkDirectory 'guest cache' }
$cacheInitiallyMissing = !(Test-Path -LiteralPath $cache)
$cacheInitiallyEmpty = $cacheInitiallyMissing -or !(Get-ChildItem -LiteralPath $cache -Force | Select-Object -First 1)
$unavailableAssets = Join-Path $WorkDirectory 'unavailable asset source'
$preparedFileNames = @('kernel/unkernel-asyncify.wasm', 'kernel/boot/initrd', 'redis/redis-rootfs.tar',
    'postgres/postgres-rootfs.tar', 'postgres/postgres-template.tar')
New-Item -ItemType Directory -Path $consumer | Out-Null
foreach ($project in 'AppHost', 'Web') {
    New-Item -ItemType Directory -Path (Join-Path $consumer $project) | Out-Null
    foreach ($file in "$project.csproj", 'Program.cs') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "$project/$file") -Destination (Join-Path $consumer "$project/$file")
    }
}
[xml] $nugetConfig = @'
<configuration>
  <packageSources>
    <clear />
    <add key="LeanSteadyLocal" value="" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="LeanSteadyLocal">
      <package pattern="LeanSteady.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
'@
$nugetConfig.configuration.packageSources.add[0].SetAttribute('value', $Feed)
$configPath = Join-Path $consumer 'NuGet.Config'
$nugetConfig.Save($configPath)
if ($DotNetSdkVersion) {
    @{ sdk = @{ version = $DotNetSdkVersion; rollForward = 'disable'; allowPrerelease = $false } } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $consumer 'global.json') -Encoding utf8
}
$projectPath = Join-Path $consumer 'AppHost/AppHost.csproj'
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$dotnetTarget = [IO.File]::ResolveLinkTarget($dotnet, $true)
$dotnetRoot = Split-Path -Parent $(if ($dotnetTarget) { $dotnetTarget.FullName } else { $dotnet })

function New-RuntimeDirectory {
    if ($IsWindows) { return [IO.Directory]::CreateTempSubdirectory('lsa-').FullName }
    # DCP log sockets have a small pathname limit, including on macOS.
    $path = Join-Path '/tmp' ('lsa-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
    return [IO.Directory]::CreateDirectory($path, 'UserRead, UserWrite, UserExecute').FullName
}

function Start-Example([string] $Services, [string] $Label, [string] $Source) {
    $settings = [Diagnostics.ProcessStartInfo]::new()
    $settings.FileName = $dotnet
    $settings.WorkingDirectory = Join-Path $consumer 'AppHost'
    $settings.ArgumentList.Add((Join-Path $consumer 'AppHost/bin/Release/net10.0/AppHost.dll'))
    $settings.ArgumentList.Add("--Example:Services=$Services")
    $settings.ArgumentList.Add('--Example:Verify=true')
    $runtime = New-RuntimeDirectory
    $settings.Environment['TEMP'] = $runtime
    $settings.Environment['TMP'] = $runtime
    $settings.Environment['TMPDIR'] = $runtime
    $settings.Environment['DOTNET_ROOT'] = $dotnetRoot
    $settings.Environment['LEANSTEADY_ASPIRE_CACHE'] = $cache
    if ($Source) { $settings.Environment['LEANSTEADY_ASPIRE_ASSET_DIRECTORY'] = $Source }
    else { [void]$settings.Environment.Remove('LEANSTEADY_ASPIRE_ASSET_DIRECTORY') }
    $settings.Environment['ASPIRE_ALLOW_UNSECURED_TRANSPORT'] = 'true'
    $settings.UseShellExecute = $false
    $settings.CreateNoWindow = $true
    $settings.RedirectStandardInput = $true
    $settings.RedirectStandardOutput = $true
    $settings.RedirectStandardError = $true
    $logPath = Join-Path $WorkDirectory "$Label.out.log"
    $errorPath = Join-Path $WorkDirectory "$Label.err.log"
    $stdout = [IO.FileStream]::new($logPath, 'CreateNew', 'Write', 'Read', 1)
    $stderr = [IO.FileStream]::new($errorPath, 'CreateNew', 'Write', 'Read', 1)
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $process = [Diagnostics.Process]::Start($settings)
        return @{
            Process = $process
            Stdout = $stdout
            Stderr = $stderr
            OutputRead = $process.StandardOutput.BaseStream.CopyToAsync($stdout)
            ErrorRead = $process.StandardError.BaseStream.CopyToAsync($stderr)
            OutputPath = $logPath
            ErrorPath = $errorPath
            Runtime = $runtime
            Clock = $clock
            Processes = @()
            Host = $null
            ReadyOrder = @()
        }
    }
    catch {
        $stdout.Dispose()
        $stderr.Dispose()
        throw
    }
}

function Wait-ExampleReady($Run, [string[]] $Names) {
    $ports = @{}
    while ($Run.Clock.Elapsed.TotalSeconds -lt $StartupTimeoutSeconds) {
        if ($Run.Process.HasExited) { throw "AppHost exited before readiness. See $($Run.OutputPath) and $($Run.ErrorPath)." }
        $readyOrder = @()
        foreach ($line in Get-Content -LiteralPath $Run.OutputPath) {
            if ($line -match '^LeanSteady example host (\S+), OS (\S+), process (\S+), runtime (.+)\.$') {
                $Run.Host = [ordered]@{
                    Rid = $Matches[1]; OsArchitecture = $Matches[2]; ProcessArchitecture = $Matches[3]; Runtime = $Matches[4]
                }
            }
            elseif ($line -match '^LeanSteady example (web|redis|postgres) ready at 127\.0\.0\.1:(\d+)$') {
                $ports[$Matches[1]] = [int]$Matches[2]
                if ($Matches[1] -notin $readyOrder) { $readyOrder += $Matches[1] }
            }
        }
        if ($Run.Host -and $ports.Count -eq $Names.Count -and @($Names | Where-Object { !$ports.ContainsKey($_) }).Count -eq 0) {
            $Run.ReadyOrder = $readyOrder
            return $ports
        }
        Start-Sleep -Milliseconds 350
    }
    throw "Resource readiness timed out. See $($Run.OutputPath) and $($Run.ErrorPath)."
}

function Get-Listeners([int[]] $Ports) {
    if ($IsWindows) {
        foreach ($line in & $netstat -ano) {
            if ($line -match '^\s*TCP\s+(\S+):(\d+)\s+(?:0\.0\.0\.0:0|\[::\]:0)\s+\S+\s+(\d+)\s*$' -and
                [int]$Matches[2] -in $Ports) {
                [pscustomobject]@{ Address = $Matches[1]; Port = [int]$Matches[2]; Owner = [int]$Matches[3] }
            }
        }
        if ($LASTEXITCODE) { throw "netstat exited with code $LASTEXITCODE." }
        return
    }

    $owner = 0
    $PSNativeCommandUseErrorActionPreference = $false
    $lines = & $lsof -nP -a "-iTCP:$($Ports -join ',')" '-sTCP:LISTEN' -Fpn
    # lsof returns one when no descriptor matches the filter.
    if ($LASTEXITCODE -notin 0, 1) { throw "lsof exited with code $LASTEXITCODE." }
    foreach ($line in $lines) {
        if ($line -match '^p(\d+)$') { $owner = [int]$Matches[1] }
        elseif ($line -match '^n(\S+):(\d+)$') {
            [pscustomobject]@{ Address = $Matches[1]; Port = [int]$Matches[2]; Owner = $owner }
        }
    }
}

function Get-ProcessSnapshot {
    if ($IsWindows) {
        Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, CreationDate, ExecutablePath | ForEach-Object {
            [pscustomobject]@{
                ProcessId = [int]$_.ProcessId; ParentProcessId = [int]$_.ParentProcessId
                Start = $_.CreationDate; Command = $_.ExecutablePath
            }
        }
        return
    }

    foreach ($line in & $envCommand LC_ALL=C $psCommand -axww -o pid=,ppid=,stat=,lstart=,command=) {
        if ($line -match '^\s*(\d+)\s+(\d+)\s+(\S+)\s+(\S+\s+\S+\s+\d+\s+\d+:\d+:\d+\s+\d+)\s*(.*)$' -and
            !$Matches[3].StartsWith('Z')) {
            [pscustomobject]@{
                ProcessId = [int]$Matches[1]; ParentProcessId = [int]$Matches[2]
                Start = $Matches[4]; Command = $Matches[5]
            }
        }
    }
    if ($LASTEXITCODE) { throw "ps exited with code $LASTEXITCODE." }
}

function Get-ExampleProcesses([int] $AppHostPid) {
    $processes = @(Get-ProcessSnapshot)
    $scope = [IO.Path]::TrimEndingDirectorySeparator($WorkDirectory) + [IO.Path]::DirectorySeparatorChar
    $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    $children = [Collections.Generic.HashSet[int]]::new()
    [void]$children.Add($AppHostPid)
    foreach ($item in $processes) {
        if ($item.ProcessId -ne $PID -and $item.Command -and $item.Command.StartsWith($scope, $comparison)) {
            [void]$children.Add($item.ProcessId)
        }
    }
    do {
        $count = $children.Count
        foreach ($item in $processes) {
            if ($children.Contains($item.ParentProcessId)) { [void]$children.Add($item.ProcessId) }
        }
    } while ($children.Count -gt $count)
    $processes | Where-Object { $children.Contains($_.ProcessId) }
}

function Get-TrackedSurvivors($Run) {
    $known = @{}
    foreach ($item in $Run.Processes) { $known[$item.ProcessId] = $item.Start }
    Get-ProcessSnapshot | Where-Object {
        $known.ContainsKey($_.ProcessId) -and $known[$_.ProcessId] -eq $_.Start
    }
}

function Stop-Example($Run, [int[]] $Ports, [string] $Signal) {
    if ($Signal -in 'SIGINT', 'SIGTERM') {
        & /bin/kill -s $Signal.Substring(3) $Run.Process.Id
        if ($LASTEXITCODE) { throw "Failed to send $Signal to AppHost PID $($Run.Process.Id)." }
    }
    else {
        $Run.Process.StandardInput.WriteLine('stop')
        $Run.Process.StandardInput.Close()
    }
    if (!$Run.Process.WaitForExit(45000)) { throw "AppHost did not exit after $Signal." }
    if ($Run.Process.ExitCode -ne 0) { throw "AppHost exited with code $($Run.Process.ExitCode)." }
    $logDeadline = [TimeSpan]::FromSeconds(10)
    [void]$Run.OutputRead.WaitAsync($logDeadline).GetAwaiter().GetResult()
    [void]$Run.ErrorRead.WaitAsync($logDeadline).GetAwaiter().GetResult()
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $survivors = @(Get-TrackedSurvivors $Run)
        $listeners = @(Get-Listeners $Ports)
        if (!$survivors.Count -and !$listeners.Count) { return }
        Start-Sleep -Milliseconds 400
    } while ($clock.Elapsed.TotalSeconds -lt 20)
    throw "AppHost shutdown left $($survivors.Count) tracked processes and $($listeners.Count) listeners."
}

function Close-Example($Run, [bool] $Stopped) {
    try {
        if (!$Stopped) {
            $Run.Processes += @(Get-ExampleProcesses $Run.Process.Id)
            if (!$Run.Process.HasExited) {
                $Run.Process.Kill($true)
                [void]$Run.Process.WaitForExit(10000)
            }
            foreach ($item in Get-TrackedSurvivors $Run) {
                Stop-Process -Id $item.ProcessId -Force -ErrorAction SilentlyContinue
            }
        }
    }
    finally {
        $Run.Stdout.Dispose()
        $Run.Stderr.Dispose()
        $Run.Process.Dispose()
    }
}

function Invoke-Example([string] $Uri, [string] $Method = 'Get', $Body, [int] $Status = 200) {
    $request = @{ Uri = $Uri; Method = $Method; TimeoutSec = 20; SkipHttpErrorCheck = $true; NoProxy = $true }
    if ($null -ne $Body) {
        $request.ContentType = 'application/json'
        $request.Body = ConvertTo-Json -InputObject $Body -Compress
    }
    $response = Invoke-WebRequest @request
    if ($response.StatusCode -ne $Status) {
        throw "$Method $Uri returned HTTP $($response.StatusCode), expected $Status."
    }
    if ($response.Content) { $response.Content | ConvertFrom-Json }
}

function Assert-RedisAuthentication([int] $Port) {
    $attempts = @(
        @{ Request = @('*1', '$4', 'PING', ''); Reply = '-NOAUTH *' },
        @{ Request = @('*2', '$4', 'AUTH', '$20', 'deliberately-invalid', ''); Reply = '-WRONGPASS *' }
    )
    $crlf = [string][char]13 + [char]10
    foreach ($attempt in $attempts) {
        $client = [Net.Sockets.TcpClient]::new()
        try {
            [void]$client.ConnectAsync('127.0.0.1', $Port).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
            $stream = $client.GetStream()
            $stream.ReadTimeout = 15000
            $bytes = [Text.Encoding]::ASCII.GetBytes(($attempt.Request -join $crlf))
            $stream.Write($bytes)
            $reader = [IO.StreamReader]::new($stream)
            try {
                if ($reader.ReadLine() -notlike $attempt.Reply) {
                    throw "Redis did not reply with $($attempt.Reply)."
                }
            }
            catch { throw "Checking Redis response $($attempt.Reply) failed: $($_.Exception.Message)" }
            finally { $reader.Dispose() }
        }
        finally { $client.Dispose() }
    }
}

function Get-CacheSnapshot {
    foreach ($name in $preparedFileNames) {
        $path = Join-Path $cache $name
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        $file = Get-Item -LiteralPath $path
        [pscustomobject]@{
            File = $name
            Modified = $file.LastWriteTimeUtc
            Sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
}

function Get-OrchestrationLogs($Run) {
    foreach ($directory in Get-ChildItem -LiteralPath $Run.Runtime -Directory -Filter 'aspire-dcp*') {
        Get-ChildItem -LiteralPath $directory.FullName -File | Where-Object { $_.Name -match '(_out|_err|\.log)$' }
    }
}

function Assert-NoCredentialLog($Run) {
    $files = @($Run.OutputPath, $Run.ErrorPath)
    $files += @(Get-OrchestrationLogs $Run | ForEach-Object { $_.FullName })
    if (Select-String -LiteralPath $files -Pattern '(?<![0-9a-fA-F])[0-9a-fA-F]{48}(?![0-9a-fA-F])' |
        Select-Object -First 1) {
        throw 'AppHost or orchestration logs contain text in the format of a generated credential.'
    }
    return $files.Count
}

function Get-AssetPreparation($Run) {
    $files = @($Run.OutputPath) + @(Get-OrchestrationLogs $Run | Where-Object Name -like '*_out' |
        ForEach-Object { $_.FullName })
    Select-String -LiteralPath $files -Pattern '^(?:\d+ \S+ )?(Prepared asset .+)$' |
        ForEach-Object { $_.Matches[0].Groups[1].Value.Trim() }
}

function Assert-GuestShutdown($Run, [string[]] $Guests) {
    $appHostLog = Get-Content -LiteralPath $Run.OutputPath -Raw
    foreach ($guest in $Guests) {
        if (!$appHostLog.Contains("LeanSteady $guest confirmed guest shutdown.")) {
            throw "AppHost did not receive the shutdown acknowledgement for $guest. See $($Run.OutputPath)."
        }
    }
    if (Get-ChildItem -LiteralPath $Run.Runtime -Directory -Filter 'leansteady-boot-*') {
        throw "AppHost shutdown left a guest boot directory in $($Run.Runtime)."
    }
    foreach ($name in (@('kernel', 'compile') + $Guests)) {
        $lockPath = Join-Path $cache ".aspire-$name.lock"
        [IO.File]::Open($lockPath, 'Open', 'ReadWrite', 'None').Dispose()
    }
}

function Invoke-Scenario([string] $Services, [string] $Label, [Guid] $Key, [switch] $CheckCleanStart,
    [Guid] $Challenge, [hashtable] $SessionProofs, [string] $Source = $AssetDirectory) {
    Write-Host "Running $Label in $consumer"
    $names = @('web')
    if ($Services -in 'both', 'redis') { $names += 'redis' }
    if ($Services -in 'both', 'postgres') { $names += 'postgres' }
    $run = Start-Example $Services $Label $Source
    $stopped = $false
    try {
        $ports = Wait-ExampleReady $run $names
        if ($run.ReadyOrder[-1] -ne 'web') {
            throw "Web became ready before its WaitFor dependencies: $($run.ReadyOrder -join ', ')."
        }
        $ready = [Math]::Round($run.Clock.Elapsed.TotalSeconds, 2)
        $run.Processes = @(Get-ExampleProcesses $run.Process.Id)
        $trackedIds = @($run.Processes | ForEach-Object { $_.ProcessId })
        $listeners = @(Get-Listeners @($ports.Values))
        if ($listeners.Count -ne $names.Count -or
            @($ports.Values | Sort-Object -Unique).Count -ne $names.Count -or
            @($listeners.Owner | Sort-Object -Unique).Count -ne $names.Count -or
            @($listeners | Where-Object { $_.Address -ne '127.0.0.1' -or $_.Owner -notin $trackedIds }).Count) {
            $details = ($listeners | ForEach-Object { "$($_.Address):$($_.Port) pid=$($_.Owner)" }) -join ', '
            throw "Expected one distinct, owned IPv4 loopback listener for each resource. Found [$details], tracked [$($trackedIds -join ', ')]."
        }
        $guestNames = @($names | Where-Object { $_ -ne 'web' })
        $runnerPlatform = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
        $runnerRid = "$runnerPlatform-$($run.Host.ProcessArchitecture.ToLowerInvariant())"
        $runnerName = if ($IsWindows) { 'LeanSteady.Aspire.Runner.exe' } else { 'LeanSteady.Aspire.Runner' }
        $runnerSuffix = "/leansteady-runner/$runnerRid/$runnerName"
        $runnerOwners = [ordered]@{}
        foreach ($guest in $guestNames) {
            $owner = ($listeners | Where-Object Port -eq $ports[$guest]).Owner
            $process = $run.Processes | Where-Object ProcessId -eq $owner
            if (!$process.Command -or $process.Command.Replace('\', '/').IndexOf($runnerSuffix, [StringComparison]::OrdinalIgnoreCase) -lt 0) {
                throw "The $guest listener is not owned by the packaged $runnerRid runner. Owner PID $owner."
            }
            $runnerOwners[$guest] = $owner
        }
        if (!$IsWindows) {
            $runner = Join-Path (Join-Path $consumer 'AppHost/bin/Release/net10.0') $runnerSuffix.TrimStart('/')
            if (![IO.File]::GetUnixFileMode($runner).HasFlag([IO.UnixFileMode]::UserExecute)) {
                throw 'The packaged Unix runner lacks user execute permission.'
            }
            if ($cacheInitiallyMissing -and [IO.File]::GetUnixFileMode($cache) -ne [IO.UnixFileMode]'UserRead, UserWrite, UserExecute') {
                throw 'The new Unix asset cache must grant access only to its owner.'
            }
        }
        $uri = "http://127.0.0.1:$($ports.web)"
        $checks = [ordered]@{
            Scenario = $Label
            AppHost = $run.Host
            Ports = $ports
            ReadySeconds = $ready
            ResourceReadyOrder = $run.ReadyOrder
            AppHostPid = $run.Process.Id
            ListenerPids = @($listeners | ForEach-Object { $_.Owner })
            TrackedPids = $trackedIds
            RunnerRid = $runnerRid
            RunnerPids = $runnerOwners
        }
        $health = Invoke-Example "$uri/health"
        if ($names -contains 'redis') {
            if ($health.redis -ne 'PONG') { throw 'Authenticated Redis PING failed.' }
            Assert-RedisAuthentication $ports.redis
            if ($CheckCleanStart) { Invoke-Example "$uri/redis/$Key" -Status 404 }
            Invoke-Example "$uri/redis/$Key" -Method Put -Body @{ value = 'redis value' } -Status 204
            if ((Invoke-Example "$uri/redis/$Key").value -ne 'redis value') { throw 'Redis SET/GET mismatch.' }
            $redisDetails = (Invoke-Example "$uri/verify/redis-version").details
            if (@($redisDetails | Where-Object { $_ -match '^os:Linux .*aarch64$' }).Count -ne 1) {
                throw 'Redis did not report Linux AArch64.'
            }
            $checks.Redis = @{
                RedisInfo = $redisDetails
                AuthenticatedPing = $true
                InvalidCredentialsRejected = $true
                SetGet = $true
                RestartIsolation = [bool]$CheckCleanStart
            }
        }
        if ($names -contains 'postgres') {
            if ($health.postgres -ne 1) { throw 'Authenticated PostgreSQL SELECT 1 failed.' }
            if (!(Invoke-Example "$uri/verify/postgres-authentication").rejected) { throw 'PostgreSQL accepted a wrong credential.' }
            $postgresVersion = (Invoke-Example "$uri/verify/postgres-version").version
            if ($postgresVersion -notmatch 'aarch64.*linux') { throw 'PostgreSQL did not report Linux AArch64.' }
            if ($CheckCleanStart) { Invoke-Example "$uri/notes/$Key" -Status 404 }
            $created = Invoke-Example "$uri/notes" -Method Post -Body @{ id = $Key; body = 'first' } -Status 201
            if ($created.id -ne $Key -or (Invoke-Example "$uri/notes/$Key").body -ne 'first') {
                throw 'PostgreSQL create/read mismatch.'
            }
            $null = Invoke-Example "$uri/notes/$Key" -Method Put -Body @{ value = 'updated' }
            if ((Invoke-Example "$uri/notes/$Key").body -ne 'updated') { throw 'PostgreSQL update/read mismatch.' }
            Invoke-Example "$uri/notes/$Key" -Method Delete -Status 204
            Invoke-Example "$uri/notes/$Key" -Status 404
            $null = Invoke-Example "$uri/notes" -Method Post -Body @{ id = $Key; body = 'restart marker' } -Status 201
            if ((Invoke-Example "$uri/notes/$Key").body -ne 'restart marker') { throw 'PostgreSQL restart marker was not stored.' }
            $transactions = Invoke-Example "$uri/notes/transactions" -Method Post
            if ((Invoke-Example "$uri/notes/$($transactions.committedId)").body -ne 'committed') {
                throw 'The PostgreSQL commit was not visible to a later request.'
            }
            Invoke-Example "$uri/notes/$($transactions.rolledBackId)" -Status 404
            $checks.Postgres = @{
                Version = $postgresVersion
                AuthenticatedSelect = $true
                InvalidCredentialRejected = $true
                Crud = $true
                CommitAndRollback = $true
                RestartIsolation = [bool]$CheckCleanStart
            }
        }
        if ($null -ne $SessionProofs) {
            $proofs = Invoke-Example "$uri/verify/session-credentials/$Challenge"
            foreach ($service in 'redis', 'postgres') {
                $proof = $proofs.$service
                if ($proof -cnotmatch '^[0-9A-F]{64}$') { throw "Missing session credential proof for $service." }
                if ($CheckCleanStart) {
                    if ($proof -ceq $SessionProofs[$service]) { throw "The $service credential was reused on restart." }
                }
                else { $SessionProofs[$service] = $proof }
            }
            if ($CheckCleanStart) { $checks.CredentialsChangedOnRestart = $true }
        }
        $checks.AssetPreparation = @(Get-AssetPreparation $run)
        $checks.CredentialScannedLogCount = Assert-NoCredentialLog $run
        $signal = if ($IsWindows) { 'standard input' } elseif ($CheckCleanStart) { 'SIGTERM' } else { 'SIGINT' }
        Stop-Example $run @($ports.Values) $signal
        $stopped = $true
        Assert-GuestShutdown $run $guestNames
        $checks.ShutdownSignal = $signal
        $checks.GuestShutdownAcknowledgements = $guestNames
        $checks.NormalExit = $true
        $checks.ReleasedPorts = $true
        $checks.ReclaimedProcesses = $true
        $checks.RemovedGuestBootDirectories = $true
        $checks.ReacquiredCacheLock = $true
        $null = Assert-NoCredentialLog $run
        $checks.CredentialLogScanPassed = $true
        return [pscustomobject]$checks
    }
    finally {
        Close-Example $run $stopped
    }
}

$oldPackageRoot = $env:NUGET_PACKAGES
$oldHttpCache = $env:NUGET_HTTP_CACHE_PATH
$env:NUGET_PACKAGES = $packages
$env:NUGET_HTTP_CACHE_PATH = Join-Path $WorkDirectory 'http cache'
try {
    $env:PATH = $consumerPath
    foreach ($name in $nodeCommands) {
        if (Get-Command $name -CommandType Application,ExternalScript -ErrorAction SilentlyContinue) {
            throw "The isolated consumer PATH still exposes $name. Launch the verifier with a PATH without Node.js or npm."
        }
    }
    Push-Location $consumer
    try {
        $restore = [Diagnostics.Stopwatch]::StartNew()
        & $dotnet restore $projectPath --configfile $configPath --disable-build-servers
        if ($LASTEXITCODE) { throw "Consumer restore failed with exit code $LASTEXITCODE." }
        $restore.Stop()
        $restoredPackage = Join-Path $packages "leansteady.aspire/$packageVersion/$($packageFile.ToLowerInvariant())"
        $restoredHash = (Get-FileHash -LiteralPath $restoredPackage -Algorithm SHA256).Hash
        if ($restoredHash -ne $feedPackageHash) { throw 'The restored LeanSteady package differs from the local feed.' }
        $build = [Diagnostics.Stopwatch]::StartNew()
        & $dotnet build $projectPath --configuration Release --no-restore --disable-build-servers
        if ($LASTEXITCODE) { throw "Consumer build failed with exit code $LASTEXITCODE." }
        $build.Stop()
    }
    finally { Pop-Location }

    $results = @()
    $assetFiles = @()
    if ($Mode -in 'all', 'both') {
        $key = [Guid]::NewGuid()
        $challenge = [Guid]::NewGuid()
        $sessionProofs = @{}
        $firstScenario = if ($cacheInitiallyEmpty) { 'both-cold' } else { 'both-existing-cache' }
        $results += Invoke-Scenario 'both' $firstScenario $key -Challenge $challenge -SessionProofs $sessionProofs
        $assetFiles = @(Get-CacheSnapshot)
        if ($assetFiles.Count -ne $preparedFileNames.Count) { throw 'Expected all five prepared asset files after the cold start.' }
        $results += Invoke-Scenario 'both' 'both-restart' $key -CheckCleanStart -Challenge $challenge -SessionProofs $sessionProofs -Source $unavailableAssets
        $sessionProofs.Clear()
        $newAssets = @(Get-CacheSnapshot)
        if ($newAssets.Count -ne $assetFiles.Count -or (Compare-Object $assetFiles $newAssets -Property File, Modified, Sha256)) {
            throw 'The second start rewrote or replaced prepared archives.'
        }
        if (!$CacheDirectory) {
            foreach ($file in $assetFiles) {
                [IO.File]::WriteAllBytes((Join-Path $cache $file.File), [byte[]]@(0, 1, 2, 3))
            }
            $results += Invoke-Scenario 'both' 'both-offline-cache-repair' $key -CheckCleanStart -Source $unavailableAssets
            $repaired = @(Get-CacheSnapshot)
            if ($repaired.Count -ne $assetFiles.Count -or (Compare-Object $assetFiles $repaired -Property File, Sha256)) {
                throw 'Offline repair did not restore the original prepared files.'
            }
            $redisArchive = Join-Path $cache "archives/leansteady-aspire-alpha.3-redis.zip"
            $redisArchiveHash = (Get-FileHash -LiteralPath $redisArchive -Algorithm SHA256).Hash
            [IO.File]::WriteAllBytes($redisArchive, [byte[]]@(0, 1, 2, 3))
            [IO.File]::WriteAllBytes((Join-Path $cache 'redis/redis-rootfs.tar'), [byte[]]@(0, 1, 2, 3))
            $results += Invoke-Scenario 'redis' 'redis-archive-and-file-repair' $key -CheckCleanStart
            $repaired = @(Get-CacheSnapshot)
            if ($repaired.Count -ne $assetFiles.Count -or (Compare-Object $assetFiles $repaired -Property File, Sha256) -or
                (Get-FileHash -LiteralPath $redisArchive -Algorithm SHA256).Hash -ne $redisArchiveHash) {
                throw 'Repair with the original asset source did not restore the archive and prepared files.'
            }
        }
    }
    $primaryCache = $cache
    foreach ($service in 'redis', 'postgres') {
        if ($Mode -notin 'all', $service) { continue }
        if (!$CacheDirectory -and $Mode -eq 'all') { $cache = Join-Path $WorkDirectory "$service only cache" }
        $results += Invoke-Scenario $service "$service-only" ([Guid]::NewGuid())
        if (!$CacheDirectory) {
            $files = @(Get-CacheSnapshot)
            $expectedNames = @($preparedFileNames | Where-Object { $_ -match "^(kernel|$service)/" })
            if ($files.Count -ne $expectedNames.Count -or (Compare-Object $expectedNames $files.File)) {
                throw "The standalone $service run did not prepare exactly its own service assets and the kernel."
            }
        }
    }
    $report = Join-Path $WorkDirectory 'verification.json'
    [pscustomobject]@{
        Consumer = $consumer
        Package = $packageFile
        FeedPackageSha256 = $feedPackageHash
        RestoredPackageSha256 = $restoredHash
        NodeAndNpmAbsentFromPath = $true
        RestoreSeconds = [Math]::Round($restore.Elapsed.TotalSeconds, 2)
        BuildSeconds = [Math]::Round($build.Elapsed.TotalSeconds, 2)
        AssetSource = if ($AssetDirectory) { 'local archives' } else { 'release asset download' }
        Cache = $primaryCache
        CacheInitiallyEmpty = $cacheInitiallyEmpty
        CacheFilesReused = $assetFiles
        Scenarios = $results
    } |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $report -Encoding utf8
    Write-Host "Passed. Verification evidence: $report"
}
finally {
    $env:PATH = $originalPath
    $env:NUGET_PACKAGES = $oldPackageRoot
    $env:NUGET_HTTP_CACHE_PATH = $oldHttpCache
}
