# Redis and PostgreSQL in a local Aspire AppHost

[한국어](README.ko.md)

This example uses Aspire 13.6.5 with .NET 10 and pins `LeanSteady.Aspire` to `0.1.0-alpha.4`. The AppHost starts authenticated Redis and PostgreSQL guests and a loopback-only ASP.NET Core application. The same local NuGet feed serves Windows x64, glibc-based Linux x64 and ARM64, and macOS Apple Silicon and Intel. NuGet restores the other dependencies from nuget.org. The runner verifies and installs the prepared kernel and each selected service's assets using .NET. [AppHost project](AppHost/AppHost.csproj)

## Running the AppHost

Extract the consumer ZIP and open its root directory. In PowerShell, set `$feed` to the absolute local feed directory or use `(Resolve-Path ./feed).Path` for the bundled feed. If the bundle includes an `assets` directory, set `LEANSTEADY_ASPIRE_ASSET_DIRECTORY` to `(Resolve-Path ./assets).Path` before starting the AppHost. Restore from the feed and nuget.org, then start the AppHost.

```powershell
dotnet restore ./samples/LeanSteadyAspire/AppHost --source $feed --source https://api.nuget.org/v3/index.json
dotnet run --project ./samples/LeanSteadyAspire/AppHost -c Release --no-restore
```

The AppHost prints the allocated web port after both guest health checks pass. The web app uses the connection strings Aspire injects, creates its PostgreSQL table in guest RAM, and checks authenticated Redis `PING` and PostgreSQL `SELECT 1` at `GET /health`. Try `PUT /redis/{guid}` and `GET /redis/{guid}` for Redis. PostgreSQL exposes `POST /notes`, `GET /notes/{guid}`, `PUT /notes/{guid}`, `DELETE /notes/{guid}`, and `POST /notes/transactions`. An update body has the shape `{"value":"example"}`. A note creation body has the shape `{"id":"<guid>","body":"example"}`. [AppHost model](AppHost/Program.cs), [HTTP handlers](Web/Program.cs)

Use Ctrl+C to stop the AppHost. Guest data lives in RAM and ends with the guest session. The HTTP routes have no application authentication and are intended for local development on a trusted workstation. [LeanSteady Aspire integration](../../docs/aspire.md)

## Verification from an empty directory

The verifier works in PowerShell 7.4 or later on Windows, Linux and macOS. Linux and macOS use `lsof` to check listener ownership and cleanup. The script copies the two example projects outside the repository, restores into a fresh NuGet package directory, and compares the restored `.nupkg` SHA-256 with the local feed. It removes directories containing Node.js or npm from the consumer's `PATH`. The default run starts both services on a clean cache, restarts with only the cached files available, exercises corruption recovery, and starts each guest in its own clean cache.

```powershell
pwsh -NoProfile -File ./samples/LeanSteadyAspire/Verify.ps1 -Feed $feed
```

The script checks the selected runner architecture, `WaitFor` readiness order, guest versions, authenticated connections, rejected credentials, Redis SET and GET, and PostgreSQL CRUD and transactions. It then checks fresh credentials and empty data after restart, cached archive reuse, graceful shutdown acknowledgements, and process and listener cleanup. The Unix restart run stops the AppHost with `SIGTERM`. The verifier records NuGet restore, build, and AppHost readiness times separately in `verification.json` and compares credential proofs in memory. Use `-AssetDirectory` for a local set of prepared ZIPs, `-Mode both` for the shared-cache scenarios, or `-Mode redis` or `-Mode postgres` for one service. `-ExpectedPackageSha256` checks the feed against a known hash. `-WorkDirectory` sets the path for the independent consumer and its report. With a user-supplied `-CacheDirectory`, the verifier skips deliberate corruption of the cache. [Verification script](Verify.ps1)
