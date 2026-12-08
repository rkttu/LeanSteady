# LeanSteady licensing

| Component | License |
| --- | --- |
| CLI (`src/LeanSteady.Cli/`) and first-party repository files outside the scopes below | [AGPL-3.0-only](LICENSES/AGPL-3.0-only.txt) |
| SDK (`src/LeanSteady.Sdk/`), `samples/`, `README.md` and `README.ko.md` | [LGPL-3.0-only](LICENSES/LGPL-3.0-only.txt), subject to the file-specific licenses below. The LGPL incorporates [GPLv3](LICENSES/GPL-3.0-only.txt). |
| [`asyncify-memory.wat`](src/LeanSteady.Sdk/asyncify-memory.wat) | [MIT](LICENSES/MIT.txt) |
| [Vendored unkernel network code](src/LeanSteady.Sdk/Network/upstream/) | [Upstream MIT license and copyright](src/LeanSteady.Sdk/Network/upstream/LICENSE-MIT) |

The SDK uses the standard LGPLv3 terms, including the combined-work provisions in section 4. When distributing an application that uses the SDK, a replaceable `LeanSteady.Sdk.dll` is one way to meet the linking condition in section 4(d), alongside the applicable source and notice requirements. Distribute the license texts and provide access to the corresponding source for the exact version of the CLI or SDK you ship.

## Kernel and guest images

The Linux kernel, BusyBox and distribution packages keep their upstream licenses. LeanSteady merges its MIT-licensed memory adapter into the kernel Wasm module. The kernel bundle contains the adapter source and its license alongside the upstream license and notices. [unkernel third-party notices](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/THIRD-PARTY.md)

For a public kernel release, provide the complete corresponding source for the exact GPL-covered binaries in the same release, including upstream patches and the scripts that build the kernel, prepare the initramfs and transform the Wasm module. The bundle's `SOURCES.txt` records the upstream revision and transformation inputs. [GPLv2 section 3](https://github.com/pithings/unkernel/blob/v0.3.0-261202-b033dc7/LICENSE#L120-L152)
