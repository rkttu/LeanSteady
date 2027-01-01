# LeanSteady OCI CLI verification

The verifier accepts a LeanSteady apphost or Native AOT executable and the sample PostgreSQL probe executable. It builds with the .NET 10 SDK and starts the CLI with an empty `PATH` and a new cache. The cold checks use Docker Hub and the pinned prepared kernel asset. Set `LEANSTEADY_KERNEL_ASSET_DIRECTORY` to use an existing copy of the prepared archive. Cached checks set the HTTP and HTTPS proxy variables to an unreachable loopback endpoint.

From the repository root, build the verifier and its PostgreSQL probe.

```sh
dotnet build scripts/oci-verification -c Release
dotnet build samples/OciImages/PostgresProbe -c Release
```

## Windows x64

Pass absolute paths or paths relative to the repository root. The verifier uses a private console to deliver Ctrl+C to the LeanSteady process. Its JSON report also appears in the calling console when the worker exits.

```powershell
& ./scripts/oci-verification/bin/Release/net10.0/OciVerification.exe `
    ./path/to/leansteady.exe `
    ./samples/OciImages/PostgresProbe/bin/Release/net10.0/PostgresProbe.exe `
    .artifacts/oci-cli/verify-win-x64
```

## Linux x64, including WSL2

Use separate build intermediates if Windows and WSL2 share the repository. The Linux verifier delivers SIGINT directly to the LeanSteady process. Use a writable location on the Linux filesystem for the result directory when measuring WSL2 cache performance.

```sh
build="$(mktemp -d)"
dotnet build scripts/oci-verification -c Release --artifacts-path "$build"
dotnet build samples/OciImages/PostgresProbe -c Release --artifacts-path "$build"
"$build/bin/OciVerification/release/OciVerification" ./path/to/leansteady \
  "$build/bin/PostgresProbe/release/PostgresProbe" "$build/verify-linux-x64"
```

## Recorded checks

The output directory must be empty. The verifier writes `verification.json`, the current `progress.json` and the CLI streams for each check. It returns exit code 1 if any check fails. The evidence records the local image inventory, service startup and stop timings, protocol results, guest exit status and host port cleanup. For an existing service, choose a fresh output directory and let the verifier request ephemeral loopback ports.

The PostgreSQL probe creates and drops a test table in the isolated guest, checks transactions and confirms that SCRAM rejects a wrong password with SQLSTATE `28P01`. It generates the correct password in memory and passes it through the CLI child's environment and the probe's private standard input. The verifier checks for secret exposure before writing redacted logs. Redis uses a disposable key and requests `SHUTDOWN NOSAVE NOW` over the same loopback forward. Nginx and PostgreSQL use the CLI's cancellation path.

The command checks cover short names, a namespace, the default tag, an explicit arm64 manifest digest, cache-miss acquisition, offline reuse and a deliberately corrupted blob in the verifier's private cache. They also cover an unprivileged image, working directory, environment inheritance and overrides, streamed output, guest exit status, invalid arguments and a conflicting port owned by the verifier.

The Nginx digest comes from the sample pins. The verifier resolves the other tags at run time, so registry changes can change its inputs. [Sample image pins](../../samples/OciImages/pins.json)
