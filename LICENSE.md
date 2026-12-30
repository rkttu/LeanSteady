# LeanSteady licensing

| Component | License |
| --- | --- |
| CLI (`src/LeanSteady.Cli/`) and first-party repository files outside the scopes below | [AGPL-3.0-only](LICENSES/AGPL-3.0-only.txt) |
| SDK (`src/LeanSteady.Sdk/`), `samples/`, `README.md`, `README.ko.md`, and the documentation in `docs/` | [LGPL-3.0-only](LICENSES/LGPL-3.0-only.txt), subject to the file-specific licenses below. The LGPL incorporates [GPLv3](LICENSES/GPL-3.0-only.txt). |
| [`asyncify-memory.wat`](src/LeanSteady.Sdk/asyncify-memory.wat) | [MIT](LICENSES/MIT.txt) |
| [Vendored unkernel network code](src/LeanSteady.Sdk/Network/upstream/) | [Upstream MIT license and copyright](src/LeanSteady.Sdk/Network/upstream/LICENSE-MIT) |
| Bundled MCP C# SDK | [Upstream license](LICENSES/MCP-CSharp-SDK.txt) and [third-party notices](LICENSES/MCP-CSharp-SDK-Notices.txt) |
| Bundled Microsoft.Extensions libraries | [MIT](LICENSES/Microsoft.Extensions-MIT.txt) |
| Bundled Wasmtime | [Apache-2.0 with LLVM exceptions](LICENSES/Wasmtime.txt) |
| Bundled .NET AppHost executables | [MIT](LICENSES/DotNet-AppHost-MIT.txt) and [.NET third-party notices](LICENSES/DotNet-AppHost-Notices.txt) |
| PNG artwork embedded in `samples/DistroLauncherIcons.cs` | [Simple Icons artwork](https://github.com/simple-icons/simple-icons/tree/0f54c2ddbf50ec971b8ae81da3188617a0aead10/icons), distributed by Simple Icons under [CC0 1.0](https://github.com/simple-icons/simple-icons/blob/0f54c2ddbf50ec971b8ae81da3188617a0aead10/LICENSE.md). The distribution names and logos identify the available images. |
| VtNetCore dependency used by the distro launcher | [Upstream MIT license](https://github.com/darrenstarr/VtNetCore/blob/master/LICENSE) |

The SDK uses the standard LGPLv3 terms, including the combined-work provisions in section 4. When distributing an application that uses the SDK, a replaceable `LeanSteady.Sdk.dll` is one way to meet the linking condition in section 4(d), alongside the applicable source and notice requirements. Distribute the license texts and provide access to the corresponding source for the exact version of the CLI or SDK you ship.

## Kernel and guest images

The Linux kernel, BusyBox and distribution packages keep their upstream licenses. LeanSteady merges its MIT-licensed memory adapter into the kernel Wasm module. The kernel bundle contains the adapter source and its license alongside the upstream license and notices. [unkernel third-party notices](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/THIRD-PARTY.md)

The release workflow attaches `leansteady-kernel-sources.tar.gz` alongside the kernel ZIP and their checksums. This archive provides the corresponding source for the GPL-covered kernel and initramfs, including the upstream patches and the scripts that build the kernel, prepare the initramfs and transform the Wasm module. Its manifest records the matching binary ZIP digest. The ZIP's `SOURCES.txt` records the upstream revision and transformation inputs. [Workflow](.github/workflows/kernel-bundle.yml), [GPLv2 section 3](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/LICENSE#L120-L152)
