# Redis in a LeanSteady guest with Aspire

This sample runs Alpine's AArch64 Redis 8.8.1 package in a LeanSteady Linux guest on Windows. Aspire 13.6.5 manages two local processes, `redis-guest` and `web`. The guest uses the official single-CPU unkernel release `v0.3.0-261211-8c60aa6`, LeanSteady's default interpreter and Linux ASLR. [unkernel release and checksums](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261211-8c60aa6), [Alpine Redis package](https://pkgs.alpinelinux.org/package/v3.25/community/aarch64/redis)

## Local run on Windows

Use PowerShell 7 and the .NET 10 SDK and runtime on Windows x64. Put Node.js 24 or later on PATH for kernel preparation. The first build restores Aspire and its local orchestrator from NuGet. Preparation downloads the kernel from GitHub, Binaryen from npm, and the root filesystem and Redis package from Alpine. The sample runs with local Windows processes and a LeanSteady guest. Run these commands from the repository root. [Alpine 3.25 ARM64 images](https://dl-cdn.alpinelinux.org/alpine/v3.25/releases/aarch64/), [Aspire executable resources](https://learn.microsoft.com/dotnet/aspire/fundamentals/orchestrate-resources)

```powershell
./samples/RedisAspire/Prepare.ps1
dotnet run --project samples/RedisAspire/AppHost -c Release
```

Preparation checks pinned SHA-256 digests for the release Wasm, Alpine 3.25.0 ARM64 minirootfs and Redis APK. It uses the SDK's Asyncify conversion and installs the APK in a one-time Alpine guest with networking disabled and Alpine's package signature checks enabled. It packages the installed `redis-server` into the base rootfs tar. Each application start imports that tar into RAM. Package registration, the Redis CLI, and the rest of the APK are only used or available during preparation. [Asset pins and preparation](RedisGuest/GuestAssets.cs), [SDK bundle prep](../../src/LeanSteady.Sdk/LeanSteadyBundle.cs)

The ignored `.artifacts/redis-aspire-prepared/` directory holds the prepared files, local integrity manifests, the Windows x64 Release executable and the Wasmtime cache. Rerun `Prepare.ps1` after SDK or RedisGuest changes, or if startup reports missing or damaged artifacts. Preparation validates existing files, repairs invalid outputs and reuses byte-identical runner files in place. It uses a new runner directory for changed output and retains previous generations on disk. The AppHost starts the selected executable directly. Rebuilding the AppHost leaves the RedisGuest executable and its Wasmtime cache identity in place. A first start with an empty native cache or a changed runner can compile the kernel and take longer. [Runner selection](RedisGuest/PreparedRunner.cs), [Wasmtime cache implementation](https://github.com/bytecodealliance/wasmtime/blob/v50.0.1/crates/cache/src/lib.rs)

For an alternate artifact directory, pass `-Artifacts <absolute path>` to `Prepare.ps1` and set `RedisGuest__Artifacts` to the same absolute path before starting the AppHost. After preparation, the usual AppHost launch can run with the locally restored packages and prepared artifacts. Docker, WSL, an external Redis server and an Aspire CLI installation are unnecessary.

For repeated starts from a Release build, run `dotnet build samples/RedisAspire/AppHost -c Release` once, then launch `./samples/RedisAspire/AppHost/bin/Release/net10.0/AppHost.exe`. This uses the same Aspire configuration and starts the same prepared RedisGuest.

## Redis readiness and HTTP round trip

Aspire allocates dynamic host ports. The SDK forwards `127.0.0.1:<redis-port>` over vsock to `127.0.0.1:6379` in Linux. The AppHost waits for the actual Redis `+PONG` response before it starts the ASP.NET Core project, and injects the endpoint as `ConnectionStrings__redis`. Once the AppHost prints `Web ready`, use its displayed port in a second PowerShell session. [AppHost configuration](AppHost/Program.cs), [Redis PING](https://redis.io/docs/latest/commands/ping/)

```powershell
$webPort = Read-Host 'Web port shown by AppHost'
$result = Invoke-RestMethod -Method Post "http://127.0.0.1:$webPort/redis/roundtrip"
if (!$result.matched -or $result.written -cne $result.read) { throw 'Redis round trip failed' }
$result
```

Each request generates a new key and value, runs `SET` with a one-minute expiry and returns HTTP 200 only after `GET` matches the original value. Ctrl+C stops the AppHost and it waits for DCP to release the processes and ports. Re-running the AppHost boots a fresh guest. [ASP.NET Core endpoint](Web/Program.cs), [DCP cleanup option](https://github.com/microsoft/aspire/blob/v13.6.5/src/Aspire.Hosting/Dcp/DcpOptions.cs)

## Verification and limits

The sample has no dashboard UI. Set `DcpPublisher__PreserveExecutableLogs=true` before launching to keep child process logs. The AppHost logs the location of the DCP temporary directory. The guest log prints the Linux release, `aarch64`, `ASLR=2`, and the Redis PID. Redis `INFO SERVER` over the forwarded port reports `os:Linux 7.3.8+ aarch64` and `executable:/usr/bin/redis-server`. [Redis INFO](https://redis.io/docs/latest/commands/info/), [guest entry point](RedisGuest/Program.cs)

The sample requests 256 MiB of guest RAM through `BootRootfsArchiveAsync`. The SDK reports the archive and writable overlay budgets at startup. With the pinned archive, those limits are 30 MiB for the imported read-only filesystem and 34 MiB for the writable root overlay. Linux and its other tmpfs mounts share the same 256 MiB. The imported tar and overlay live in memory. `RedisGuest__MemoryMiB` overrides the sample value in 64 MiB steps. The SDK checks the archive size against the RAM budget before boot. [SDK boot API](../../src/LeanSteady.Sdk/LeanSteadyKernel.cs), [Rootfs memory calculation](../../src/LeanSteady.Sdk/RootfsArchive.cs)

Both listeners bind to IPv4 loopback. Any local client can access the unauthenticated Redis port. Redis uses `maxmemory 64mb` with the `noeviction` policy. Redis accounts for data and some internal memory in this limit, so usable payload depends on key sizes, value sizes and workload. This setting does not cap total guest RAM or the host process working set. RDB snapshots and AOF are disabled. The guest filesystem and keys disappear when the session stops. The guest's startup warning about memory overcommit concerns background save and replication. [Redis eviction](https://redis.io/docs/latest/develop/reference/eviction/), [Redis persistence](https://redis.io/docs/latest/operate/oss_and_stack/management/persistence/)

To run RedisGuest on its own, read the installed runner generation from `runner.json`. The executable prints the dynamically allocated loopback port. Use Ctrl+C to exit.

```powershell
$env:REDIS_GUEST_ARTIFACTS = (Resolve-Path .artifacts/redis-aspire-prepared).Path
$env:REDIS_HOST_PORT = '0'
$runner = Get-Content (Join-Path $env:REDIS_GUEST_ARTIFACTS 'runner.json') -Raw | ConvertFrom-Json
& (Join-Path $env:REDIS_GUEST_ARTIFACTS "runner/$($runner.Generation)/RedisGuest.exe")
```
