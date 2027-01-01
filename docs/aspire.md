# LeanSteady guests in Aspire

`LeanSteady.Aspire` runs Redis 8.8.1 and PostgreSQL 18.7 in separate ARM64 Alpine 3.25 guests for local development and integration tests. This prerelease uses the .NET 10 SDK and runtime and Aspire 13.6.5. A single package includes framework-dependent runners and the Wasmtime 50.0.1 native library for Windows x64, glibc-based Linux x64 and ARM64, and macOS Apple Silicon and Intel. Aspire starts a local runner that matches the AppHost process architecture. The guest remains ARM64 across all five hosts. [Aspire executable resources](https://learn.microsoft.com/dotnet/aspire/fundamentals/orchestrate-resources)

## NuGet installation

Run `dotnet add package LeanSteady.Aspire --version 0.1.0-alpha.4` in the AppHost project to install from NuGet.org. The bundled runner includes the SDK updates for OCI registry token renewal and padded gzip layers. The Aspire resource APIs continue to use the prepared Redis and PostgreSQL guests.

## Local NuGet feed

Pack the integration in Release mode from the alpha.4 source. The feed receives `LeanSteady.Aspire.0.1.0-alpha.4.nupkg`.

```powershell
dotnet pack src/LeanSteady.Aspire/LeanSteady.Aspire.csproj -c Release -o .artifacts/nuget
```

Add the resulting directory as a NuGet source for your .NET 10 Aspire AppHost alongside its usual sources. For example, use `dotnet nuget add source "/path/to/local feed" --name LeanSteadyLocal`. Add `<PackageReference Include="LeanSteady.Aspire" Version="0.1.0-alpha.4" />` to the AppHost project and restore. The package places runners under `leansteady-runner/<rid>/` in both build and publish output. Both resource APIs report the detected OS and process architecture before launch if the package lacks a matching runner. [NuGet package sources](https://learn.microsoft.com/nuget/reference/nuget-config-file#package-source-sections)

## AppHost resources and health checks

Reference each resource to pass its connection string and use `WaitFor` to gate the dependent application on its protocol health check. The resource names below also become the keys for `GetConnectionString("redis")` and `GetConnectionString("postgres")` in the dependent project.

```csharp
var builder = DistributedApplication.CreateBuilder(args);
var redis = builder.AddLeanSteadyRedis("redis");
var postgres = builder.AddLeanSteadyPostgres("postgres");

builder.AddProject<Projects.Web>("web")
    .WithReference(redis).WaitFor(redis)
    .WithReference(postgres).WaitFor(postgres);

await builder.Build().RunAsync();
```

Aspire allocates a dynamic port for each resource. LeanSteady listens on `127.0.0.1` and forwards TCP to the corresponding guest. Readiness comes from an authenticated Redis `PING` expecting `PONG` and an authenticated PostgreSQL `SELECT 1`. Either resource works on its own. The combined example exercises both through the dependent ASP.NET Core application's HTTP endpoints. [Runnable example and verification script](https://github.com/rkttu/LeanSteady/tree/main/samples/LeanSteadyAspire)

## Prepared guests and offline cache recovery

Alpha.4 reuses the three prepared ZIPs from alpha.3. The kernel ZIP contains portable Wasm prepared from the official single-CPU unkernel release and its initramfs. The Redis and PostgreSQL ZIPs contain separate Alpine ARM64 root filesystems. The PostgreSQL ZIP also contains a credential-free cluster template. The runner fetches the kernel and only the service ZIPs it uses. It verifies the pinned size and SHA-256 of each ZIP and each extracted file before installing them. The guest uses the default interpreter and Linux ASLR. Installing the package, starting a guest with an empty cache and recovering damaged files all work without Node.js or npm. The first launch still compiles Wasm locally with Wasmtime. [Official unkernel release](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261211-8c60aa6), [Asset pins](https://github.com/rkttu/LeanSteady/blob/main/src/LeanSteady.Aspire.Runner/prepared-assets.json)

By default, the runner uses the dedicated GitHub prerelease for asset downloads. Set `LEANSTEADY_ASPIRE_ASSET_DIRECTORY` to a directory containing the same ZIPs to install from local files and disable the runner's online download. If the extracted files are damaged, the runner first tries the verified ZIP retained in the cache. A damaged or missing ZIP requires a fresh copy from the configured source. The AppHost resolves a relative override from its directory. For an offline AppHost build, restore NuGet dependencies into the local package cache in advance or bring an offline feed as well. [Alpha.3 asset download location](https://github.com/rkttu/LeanSteady/releases/tag/v0.1.0-alpha.3-aspire-assets)

The runner uses `%LOCALAPPDATA%\LeanSteady\Aspire\v2` on Windows, `$XDG_CACHE_HOME/LeanSteady/Aspire/v2` on Linux when `XDG_CACHE_HOME` is absolute, and `$HOME/.cache/LeanSteady/Aspire/v2` on Linux otherwise. On macOS it uses `$HOME/Library/Caches/LeanSteady/Aspire/v2`. Set `LEANSTEADY_ASPIRE_CACHE` to choose a different writable directory. Runners sharing a cache coordinate each archive installation and the first Wasmtime compilation. Each session boots and writes to its own guest. Keep the cache under an account you trust because Wasmtime stores native code there. [XDG Base Directory Specification](https://specifications.freedesktop.org/basedir-spec/latest/)

## Asset preparation for maintainers

Building the nupkg uses the checked-in asset pins and .NET 10 SDK. Rebuilding the guest ZIPs is a separate build task that uses Node.js 24 or later for the pinned Binaryen tools. The preparation flow verifies the official Wasm and Alpine inputs by SHA-256, prepares Asyncify Wasm, installs pinned signed APKs inside the build guest, and exports the service root filesystems. The builder runs PostgreSQL initdb with local peer authentication and remote authentication disabled. PostgreSQL generates cluster identity and control state at initdb time. The package pins the exact published snapshot. [Binaryen 132](https://github.com/WebAssembly/binaryen/tree/version_132), [PostgreSQL initdb](https://www.postgresql.org/docs/18/app-initdb.html)

## Temporary storage and credentials

Redis uses 256 MiB and PostgreSQL uses 384 MiB of guest RAM by default. Redis disables persistence. PostgreSQL copies an empty template into guest RAM and retains its normal WAL and sync settings. Template copies share the template's system identifier. Ctrl+C stops the AppHost on all supported hosts. Unix also supports `SIGTERM`. During a normal stop, the AppHost asks its runners to release their guest sessions and loopback listeners before Aspire completes resource cleanup. Each new guest starts with empty application data. The cache stores preparation artifacts. [PostgreSQL WAL settings](https://www.postgresql.org/docs/18/runtime-config-wal.html)

The AppHost supplies generated credentials for each launch through process environments. The PostgreSQL connection uses SCRAM without TLS on loopback. Other processes running with sufficient local privileges can inspect a process environment. These resources are intended for local development and disposable integration tests. [PostgreSQL password authentication](https://www.postgresql.org/docs/18/auth-password.html)

See the [NuGet verification and publishing runbook](https://github.com/rkttu/LeanSteady/blob/main/docs/aspire-nuget.md) for the CI artifact names and release operator settings.
