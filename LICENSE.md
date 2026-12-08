# Repository licensing

First-party CLI code and other first-party files use [AGPL-3.0-only](LICENSES/AGPL-3.0-only.txt), subject to the scopes below.

`src/Unkernel.Sdk/`, `samples/`, `README.md`, `README.ko.md` use [LGPL-3.0-only](LICENSES/LGPL-3.0-only.txt), subject to the file-specific licenses below. The LGPL incorporates [GPLv3](LICENSES/GPL-3.0-only.txt).

The memory adapter [`src/Unkernel.Sdk/asyncify-memory.wat`](src/Unkernel.Sdk/asyncify-memory.wat) uses [MIT](LICENSES/MIT.txt).

The vendored unkernel network code retains the [upstream MIT license and copyright](src/Unkernel.Sdk/Network/upstream/LICENSE-MIT).

Third-party code and guest binaries retain their upstream licenses. For public releases of the kernel bundle, provide the complete corresponding source for its GPL-covered binaries, including upstream patches and the build scripts, alongside the exact binaries.
