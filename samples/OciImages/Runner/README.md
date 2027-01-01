# Pinned Docker Official Images with the LeanSteady SDK

The sample pulls the pinned `linux/arm64` Redis, Nginx and PostgreSQL Alpine images, merges their layers into Linux rootfs tar archives and boots the images in LeanSteady. The C# image APIs use .NET standard libraries. The sample uses Wasmtime for guest execution and Npgsql for the PostgreSQL probe. [Original Python PoC and results](../RESULTS.ko.md) [한국어 안내](README.ko.md)

## Image preparation and cache reuse

Run these commands from the repository root with the .NET 10 SDK or later. The first pull needs Docker Hub access. The first build can use NuGet. The image path invokes no Python, host `tar`, Docker or Podman. Use `--work DIRECTORY` to select another cache and output location. Give each concurrent sample run a separate work directory.

```sh
dotnet build samples/OciImages/Runner -c Release -p:RestoreLockedMode=true
dotnet run --project samples/OciImages/Runner -c Release --no-build -- prepare all
dotnet run --project samples/OciImages/Runner -c Release --no-build -- prepare all --offline
```

`pins.json` fixes the index and ARM64 manifest. Every pull rechecks cached objects against their descriptor size and SHA-256. An offline pull fails if an object is missing or corrupt. An online pull can repair that entry. Each merge rechecks the layer descriptors and uncompressed diff IDs before publishing the guest archive. The default work directory is `.artifacts/oci-sdk`. `prepare.json` and `prepare-offline.json` record the preparation separately. [Pins](../pins.json) [OCI config](https://github.com/opencontainers/image-spec/blob/main/config.md)

## Guest execution and service checks

The second and third commands use a prepared kernel. The first command prepares the official unkernel bundle through LeanSteady's existing CLI and requires Node.js 24 or later, access to GitHub and access to the npm registry for Binaryen. You can skip that command and supply `--kernel DIRECTORY` if you already have the bundle. Image preparation and guest verification with a prepared bundle do not launch Node.js.

```sh
dotnet run --project src/LeanSteady.Cli -c Release -- --prepare .artifacts/oci-sdk/kernel
dotnet run --project samples/OciImages/Runner -c Release --no-build -- verify all --offline
dotnet run --project samples/OciImages/Runner -c Release --no-build -- verify all --offline --redis-shutdown-command --postgres-scram
```

The baseline runs the original Entrypoint, Cmd and environment, with a temporary PostgreSQL password. The adjusted run uses Redis `SHUTDOWN NOSAVE NOW` and adds `POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256` to PostgreSQL. The unadjusted run can exit with code 1 when Redis exceeds the shutdown limit or PostgreSQL accepts an incorrect password. The verifier checks Redis reads and writes, Nginx's stock welcome page, PostgreSQL authentication and transactions, executable provenance, clean shutdown and port cleanup. It records baseline and adjusted results in `verify.json` and `verify-adjusted.json`. Each forward uses a temporary IPv4 loopback port. You can pass `redis`, `nginx`, or `postgres` in place of `all`. [Verification results](../SDK-RESULTS.ko.md)

## Calling the image SDK from C#

Reference `src/LeanSteady.Sdk/LeanSteady.Sdk.csproj` from your .NET 10 project. This example reads the Redis pin, downloads and verifies its layered rootfs, and exposes the original arguments for the caller to use with the guest session API.

```csharp
using LeanSteady.Sdk.Oci;

var pins = await OciImagePin.LoadAsync("samples/OciImages/pins.json");
using var registry = new OciRegistryClient(".artifacts/oci-sdk/registry");
OciImage image = await registry.PullAsync(pins["redis"]);
await OciLayerMerger.MergeAsync(image.Layers, ".artifacts/oci-sdk/redis-rootfs.tar");
string[] arguments = [.. image.RuntimeConfig.Entrypoint, .. image.RuntimeConfig.Cmd];
Console.WriteLine(string.Join(' ', arguments));
```

Pass `offline: true` to `PullAsync` to require cached objects. Both `PullAsync` and `MergeAsync` accept cancellation tokens. To resolve current tags for a separate experiment, use the sample's `resolve --pins FILE` command with a new destination. A pin fixed to a known digest verifies content identity. Publisher signature verification is outside this API. [SDK image models](../../../src/LeanSteady.Sdk/Oci/OciImage.cs) [Guest launch sample](../Host/Program.cs)

## Layer format and guest scope

The image SDK accepts standard OCI tar and gzip layers and Docker schema 2 gzip layers. It rejects unsupported archive types, including device nodes, FIFOs and sparse records, and recognized extended attributes and ACLs. The merger records Linux ownership, permissions and links in the tar. The guest applies the tar to an in-memory overlay. The sample supports explicit loopback forwards and ephemeral data. Persistent volumes, OCI runtime policies, and untrusted-workload isolation are outside this sample's scope. [OCI layer format](https://github.com/opencontainers/image-spec/blob/main/layer.md)
