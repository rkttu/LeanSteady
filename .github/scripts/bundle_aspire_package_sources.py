"""Archive the exact first-party source used to package the Aspire integration."""

import argparse
import hashlib
import json
from pathlib import Path
import subprocess
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[2]
TREES = (
    "src/LeanSteady.Aspire", "src/LeanSteady.Aspire.Runner", "src/LeanSteady.Sdk",
    "scripts/aspire-assets", "samples/LeanSteadyAspire",
)
PREPARATION_TREES = ("src/LeanSteady.Sdk", "scripts/aspire-assets")
PREPARATION_FILES = (
    "LICENSE.md", "LICENSES/GPL-3.0-only.txt", "LICENSES/LGPL-3.0-only.txt", "LICENSES/MIT.txt",
    "LICENSES/Wasmtime.txt", "src/Directory.Build.props",
    "samples/RedisAspire/RedisGuest/ArtifactFiles.cs", "samples/RedisAspire/RedisGuest/GuestAssets.cs",
    "samples/PostgresAspire/PostgresGuest/PostgresAssets.cs", "samples/PostgresAspire/PostgresGuest/PostgresCluster.cs",
    "samples/PostgresAspire/PostgresGuest/PostgresServer.cs", "samples/PostgresAspire/PostgresGuest/packages.json",
    "src/LeanSteady.Aspire.Runner/prepared-assets.json",
)
FILES = (
    "LICENSE.md", "README.md", "README.ko.md", "FAQ.md", "FAQ.ko.md",
    "LICENSES/AGPL-3.0-only.txt", "LICENSES/GPL-3.0-only.txt", "LICENSES/LGPL-3.0-only.txt",
    "LICENSES/MIT.txt", "LICENSES/Wasmtime.txt", "LICENSES/DotNet-AppHost-MIT.txt",
    "LICENSES/DotNet-AppHost-Notices.txt", "docs/aspire.md", "docs/aspire.ko.md",
    "src/Directory.Build.props", "samples/Directory.Build.targets",
    "samples/RedisAspire/RedisGuest/ArtifactFiles.cs", "samples/RedisAspire/RedisGuest/GuestAssets.cs",
    "samples/RedisAspire/RedisGuest/RedisServer.cs", "samples/PostgresAspire/PostgresGuest/PostgresAssets.cs",
    "samples/PostgresAspire/PostgresGuest/PostgresCluster.cs", "samples/PostgresAspire/PostgresGuest/PostgresServer.cs",
    "samples/PostgresAspire/PostgresGuest/packages.json",
    ".github/scripts/bundle_aspire_consumer.py", ".github/scripts/bundle_aspire_package_sources.py",
    ".github/scripts/verify_aspire_package.py", ".github/scripts/verify_aspire_assets.py",
)


def checksum(path):
    with path.open("rb") as content:
        return hashlib.file_digest(content, "sha256").hexdigest()


def add(archive, name, content):
    entry = ZipInfo(name, (1980, 1, 1, 0, 0, 0))
    entry.create_system = 3
    entry.external_attr = 0o100644 << 16
    archive.writestr(entry, content, compress_type=ZIP_DEFLATED, compresslevel=9)


def source_paths(files, trees):
    sources = set(files)
    for name in trees:
        root = ROOT / name
        sources.update(
            path.relative_to(ROOT).as_posix()
            for path in root.rglob("*")
            if path.is_file() and not set(path.relative_to(root).parts) & {"bin", "obj", "__pycache__"}
        )

    return sorted(sources)


def write_sources(destination, sources, manifest):
    manifest["files"] = {}
    with ZipFile(destination, "x") as archive:
        for name in sources:
            content = (ROOT / name).read_bytes()
            manifest["files"][name] = hashlib.sha256(content).hexdigest()
            add(archive, name, content)
        add(archive, "SOURCE-MANIFEST.json", (json.dumps(manifest, indent=2) + "\n").encode())
    print(f"{checksum(destination)}  {destination}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("nupkg", type=Path, nargs="?")
    parser.add_argument("--preparation", type=Path, help="write only the source needed to prepare the guest ZIPs")
    parser.add_argument("--sdk-version", required=True, help=".NET SDK version used to build the selected artifacts")
    args = parser.parse_args()
    if (args.nupkg is None) == (args.preparation is None):
        parser.error("provide either the local nupkg or the --preparation output path")
    base = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    if args.preparation:
        pin_path = ROOT / "src/LeanSteady.Aspire.Runner/prepared-assets.json"
        pins = json.loads(pin_path.read_bytes())
        manifest = {
            "baseRepository": "https://github.com/rkttu/LeanSteady",
            "baseCommit": base,
            "sourceOrigin": "The exact local first-party code used to prepare the distribution assets.",
            "dotnetSdk": args.sdk_version,
            "preparedAssets": pins,
        }
        write_sources(args.preparation, source_paths(PREPARATION_FILES, PREPARATION_TREES), manifest)
        return

    destination = args.nupkg.parent.parent / f"{args.nupkg.stem}.sources.zip"
    manifest = {
        "package": {"name": args.nupkg.name, "sha256": checksum(args.nupkg)},
        "baseRepository": "https://github.com/rkttu/LeanSteady",
        "baseCommit": base,
        "sourceOrigin": "The selected local package build inputs, including the alpha.3 changes.",
        "dotnetSdk": args.sdk_version,
        "packCommand": "dotnet pack src/LeanSteady.Aspire/LeanSteady.Aspire.csproj -c Release -o feed",
        "dependencies": {
            "wasmtimeDotnet": "https://github.com/bytecodealliance/wasmtime-dotnet/tree/4aac1a5958f4da2dadca4ae84e16004516372dd6",
            "wasmtimeNative": "https://github.com/bytecodealliance/wasmtime/releases/tag/v50.0.1",
            "dotnetAppHost": "https://github.com/dotnet/runtime/tree/70751fcf866e05a69b085a8d9e233b5da81aef80",
        },
    }
    write_sources(destination, source_paths(FILES, TREES), manifest)


if __name__ == "__main__":
    main()
