# LeanSteady releases

[Project README](../README.md) | [Usage guide](usage.md) | [Verification](verification.md)

## Building and attaching a tagged release

A pushed `v*` tag runs the [kernel bundle workflow](../.github/workflows/kernel-bundle.yml). The workflow builds the kernel ZIP and its matching source archive. It verifies the kernel on Windows x64 and Linux x64 and checks the source archive against the ZIP, pinned source digests, and LeanSteady commit. In the same run, the [Native AOT workflow](../.github/workflows/native-aot.yml) publishes the CLI for Windows and Linux x64 and verifies the MCP server and Alpine SDK sample on both platforms. Its Linux job also installs and verifies the [CLI .NET tool](mcp.md).

After all checks pass, a single job attaches the following files to the tag's GitHub release. It creates a draft if the tag has no release.

| Asset | Contents |
| --- | --- |
| `leansteady-win-x64.tar.gz` | Native AOT CLI for Windows x64, its Wasmtime library, and license notices |
| `leansteady-linux-x64.tar.gz` | Native AOT CLI for Linux x64, its Wasmtime library, and license notices |
| `leansteady-kernel.zip` | Portable Wasm kernel and initramfs |
| `leansteady-kernel.zip.sha256` | SHA-256 checksum of the kernel ZIP |
| `leansteady-kernel-sources.tar.gz` | Corresponding kernel and initramfs source archive |
| `leansteady-kernel-sources.tar.gz.sha256` | SHA-256 checksum of the source archive |

The attachment job compares existing same-name assets byte for byte before uploading missing assets. It stops on a byte mismatch. A failed attachment job can be retried with the artifacts from that run. A manual kernel bundle run on a branch keeps its outputs as workflow artifacts. See [GitHub's release management guide](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository).

## Kernel source archive

The source archive contains the Linux base tree, unkernel patches and build scripts, BusyBox and its Alpine build inputs, the guest tools and driver inputs, and the matched LeanSteady source. Its `SOURCE-MANIFEST.json` records the binary ZIP's digest and the source inputs. [Source packaging](../.github/scripts/kernel_sources.py), [Source lock](../.github/kernel-sources.json), [Kernel bundle licensing](../LICENSE.md#kernel-and-guest-images)

## Native AOT dependencies

The Native AOT workflow pins the .NET SDK and uses separate `packages.aot.<rid>.lock.json` files for the AOT dependency graphs. When the pinned SDK or dependencies change, regenerate each lock on its matching x64 host with that SDK and `dotnet restore src/LeanSteady.Cli/LeanSteady.Cli.csproj -p:RuntimeIdentifier=<rid> -p:PublishAot=true --force-evaluate`.
