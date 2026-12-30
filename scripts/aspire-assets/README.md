# Prepared assets for LeanSteady Aspire alpha.3

The builder uses the official single-CPU unkernel release
`v0.3.0-261211-8c60aa6` at commit `8c60aa603a3e57e385b2abc7217702faf9a6cf81`.
It verifies the Wasm and Alpine package inputs by their pinned hashes. The
guest build installs the PostgreSQL APK set offline with signature verification.
The packaging script selects the runtime files and normalizes archive metadata.

The build uses .NET, Node.js 24 or later for Binaryen 132.0.0, and Python 3.11
or later for TAR and ZIP generation. The npm command is optional because the
builder downloads the pinned Binaryen archive directly. The released ZIPs were
prepared with .NET SDK 11.0.100 targeting .NET 10, Node.js 26.13.1, and Python
3.15.3 with zlib 1.3.1.zlib-ng. Use the same ZIP implementation for byte
comparisons.

Run the following commands from the extracted preparation-source directory.
Choose a new output directory for the packaging step.

```powershell
dotnet run --project scripts/aspire-assets/PrepareGuestAssets.csproj -c Release -- prepare out/staging
python scripts/aspire-assets/package_assets.py out/staging out/portable
```

The resulting Wasm, initramfs and root filesystems reproduced their released
bytes using the same inputs. A new PostgreSQL `initdb` produces new cluster
control state, WAL and statistics. To reproduce the exact PostgreSQL ZIP,
verify the released PostgreSQL archive with `prepared-assets.json`, extract its
`postgres-template.tar` to `out/staging`, and rerun the packaging step in a
new output directory. The template contains no session credentials, rejects
host connections and holds only the default PostgreSQL databases. Each session
assigns its own password before opening the TCP listener.

Alpine mirrors can retire the pinned input APKs. The build rejects substitutions
whose digests differ. Retain the verified staging inputs for later builds. The
release's corresponding-source archives identify the exact Alpine package
recipes, upstream sources, patches and license texts.
