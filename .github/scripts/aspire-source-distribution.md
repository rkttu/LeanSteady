# Corresponding source for the prepared LeanSteady Aspire guest assets

`SOURCE-MANIFEST.json` identifies the binary ZIPs covered by this archive and records their SHA-256 digests. It also identifies each pinned source download, the Alpine recipe revisions, and the archive entries. The `notices/` directory contains upstream licenses and notices copied from their source archives. Those upstream source archives also retain the notices for their bundled code.

## Official unkernel and the prepared Wasm

The kernel asset uses the official [single-CPU unkernel release](https://github.com/pithings/unkernel/releases/tag/v0.3.0-261211-8c60aa6) at commit `8c60aa603a3e57e385b2abc7217702faf9a6cf81`. The `kernel/` directory includes the upstream build scripts, GPL license, third-party notices, Linux and LLVM patch sets, and guest tools in the unkernel source archive. The Linux base is 7.3.8 at commit `5c986616994475d0e5f56f22dfddd2fadcd2c07b`. Binaryen 133 is the upstream release tool. LeanSteady uses Binaryen 132 and its MIT-licensed memory adapter to prepare the emitted Wasm for Wasmtime.

The official boot image uses Alpine 3.24's static BusyBox 1.37.0-r32. Its Alpine recipe identifies the configuration and patch set. The build log identifies the packages used to build it. The accompanying Alpine source inputs include the statically linked musl, GCC runtime, utmps and skalibs sources. The release scripts and source archives are sufficient to inspect or rebuild the upstream components. The exact signed historical BusyBox APK has aged out of the Alpine package mirrors. The normal LeanSteady preparation therefore starts from the SHA-256-pinned official Wasm, which already embeds it.

## Redis and PostgreSQL guest filesystems

`rootfs-package-owners.json` lists the files kept from each original Alpine 3.25 package and the commit that identifies its APKBUILD and patches. The `alpine/v3.25/` directory contains those recipes and the original source files listed in their upstream checksums. The Redis asset distributes Redis 8.8.1-r0 under the AGPL-3.0-only option of the Alpine package. Its source comes from the Redis release tarball and the Alpine community packaging revision. PostgreSQL 18.7-r1 and the libpq 19.0-r1 dependency use the PostgreSQL License. The rootfs also carries library components under the licenses in the package owner inventory.

The guest BusyBox 1.38.0-r9 build incorporates utmps 0.1.3.4-r1 and skalibs 2.16.0.0-r0. The guest sources include their Alpine recipes and original code as well as the build log and build headers.

LeanSteady's guest builder installs the signed, SHA-256-pinned input APKs, selects the runtime files, and exports a clean PostgreSQL cluster seeded without a password. The package pins the released seed by hash. Creating a new seed with `initdb` can give it a different system identifier and different WAL bytes, even though the recipe and startup behavior are the same. The accompanying `leansteady-aspire-alpha.3-preparation-source.zip` contains the LeanSteady SDK and guest preparation code needed to run the builder.
