# Docker Official ARM64 images on LeanSteady

[한국어 실행 안내](README.ko.md) | [Verification report in Korean](RESULTS.ko.md)

This Windows x64 sample runs Docker Hub's `library/redis:alpine`, `library/nginx:alpine`, and `library/postgres:alpine` under LeanSteady's default kwemu interpreter. It uses the existing official unkernel bundle, each image's ARM64 layers, and the image's entrypoint and default arguments. The sample needs Python 3.11 or later, the .NET 10 SDK or a compatible newer SDK with the .NET 10 runtime, Node.js 24 or later for kernel preparation, and a few GiB of free disk space. The first run needs access to NuGet, GitHub, npm and Docker Hub. It uses no Docker, Podman or WSL.

## Preparation and baseline

Run these PowerShell commands from the LeanSteady repository root or the extracted source ZIP root. The baseline is expected to return exit code `1` on the pinned images because Redis can time out after SIGTERM and the PostgreSQL loopback rule accepts an incorrect password.

```powershell
dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts/oci-poc/kernel
python -B -m unittest discover -s samples/OciImages -v
python -B samples/OciImages/run.py prepare all
python -B samples/OciImages/run.py verify all --offline
```

The launcher uses fresh guest filesystems on every invocation. It generates the PostgreSQL password in memory and passes it over private standard-input pipes. Each service gets an ephemeral host port bound to `127.0.0.1`. `--offline` restricts registry access to the local cache. The .NET builds can still contact configured package sources if dependencies are missing.

## Verification with the two observed adjustments

Run the same images with Redis protocol shutdown and PostgreSQL TCP password authentication. For a single guest, specify `redis`, `nginx` or `postgres` in place of `all`.

```powershell
python -B samples/OciImages/run.py verify all --offline --redis-shutdown-command --postgres-scram
```

`--redis-shutdown-command` sends `SHUTDOWN NOSAVE NOW` to Redis after the checks. `--postgres-scram` adds `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256`. The PostgreSQL probe confirms successful SQL, rejects an incorrect password with SQLSTATE `28P01` and checks write visibility, commit and rollback across sessions. Redis uses a temporary RESP key. Nginx must return HTTP 200 and the stock welcome page.

## Artifacts and pinned inputs

`prepare.json`, `verify.json`, `verify-adjusted.json`, and guest logs go under `.artifacts/oci-poc` by default. The JSON files include startup and shutdown timings, host process memory, binary SHA-256, and port cleanup. Use `--work <directory>` for a separate cache, logs and merged archives, and `--kernel <directory>` to point at a previously prepared kernel. Use one writable work directory per concurrent run.

`pins.json` fixes both the Docker Hub image index and the Linux ARM64/v8 manifest. The cache verifies descriptor sizes and SHA-256 before reuse. The layer merger verifies the uncompressed diff IDs each time it builds a guest tar. To evaluate new tag contents separately, supply a new pin output path. The sample launcher continues to use its checked-in `pins.json` until you intentionally replace those pins.

```powershell
python -B samples/OciImages/registry.py all --cache .artifacts/oci-poc/registry `
    --lock .artifacts/oci-poc/new-pins.json --resolve
```

## Isolation and supported scope

The host stores verified blobs and creates a single tar using Linux paths and numeric ownership. Only the guest extracts that tar. Image member paths cannot select host files or traverse archive symlink ancestors. The SDK boots an in-memory writable overlay, performs the guest command through vsock, and forwards explicitly selected IPv4 loopback ports. Guest outbound networking and host directory mounts remain disabled. Same-host processes can reach the temporary listener while the probe runs.

This proof of concept covers these three official images. It does not implement a general OCI runtime, persistent image volumes, healthchecks, runtime capability policy, user namespaces, resource cgroups, or a production sandbox. It rejects device files, FIFOs, sparse entries and recognized extended attributes and ACLs in layers. For a nonempty image `User`, the sample delegates to `gosu` or `su-exec` already present in the image. All three pins leave `User` unset.
