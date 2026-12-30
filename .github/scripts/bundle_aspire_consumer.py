#!/usr/bin/env python3
"""Create the standalone LeanSteady Aspire consumer ZIP from a packed nupkg."""

import argparse
import hashlib
import shutil
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZIP_STORED, ZipFile, ZipInfo


REPO = Path(__file__).resolve().parents[2]
SAMPLE = Path("samples/LeanSteadyAspire")
SAMPLE_FILES = (
    "AppHost/AppHost.csproj",
    "AppHost/Program.cs",
    "Web/Web.csproj",
    "Web/Program.cs",
    "README.md",
    "README.ko.md",
    "Verify.ps1",
)
DOC_FILES = ("docs/aspire.md", "docs/aspire.ko.md", "LICENSE.md")


def zip_entry(name: str, compressed: bool = True) -> ZipInfo:
    entry = ZipInfo(name, (1980, 1, 1, 0, 0, 0))
    entry.create_system = 3
    entry.external_attr = 0o100644 << 16
    entry.compress_type = ZIP_DEFLATED if compressed else ZIP_STORED
    return entry


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path, help="packed LeanSteady.Aspire nupkg")
    parser.add_argument("output_directory", type=Path, help="destination for the consumer ZIP")
    parser.add_argument("--asset-directory", type=Path, help="include the verified asset ZIPs in a local bundle")
    parser.add_argument("--source", type=Path, action="append", default=[], help="include a source archive or notice")
    args = parser.parse_args()

    project = ET.parse(REPO / SAMPLE / "AppHost/AppHost.csproj")
    reference = project.find(".//PackageReference[@Include='LeanSteady.Aspire']")
    if reference is None:
        parser.error("the sample must reference the LeanSteady.Aspire package")
    pinned = reference.attrib.get("Version", "")
    if not pinned.startswith("[") or not pinned.endswith("]") or "," in pinned:
        parser.error("the sample must pin one LeanSteady.Aspire package version")
    package_name = f"LeanSteady.Aspire.{pinned[1:-1]}.nupkg"
    if not args.package.is_file() or args.package.name != package_name:
        parser.error(f"the sample expects {package_name}")

    assets = {f"feed/{package_name}": args.package}
    assets.update({(SAMPLE / name).as_posix(): REPO / SAMPLE / name for name in SAMPLE_FILES})
    assets.update({name: REPO / name for name in DOC_FILES})
    licenses = ("AGPL-3.0-only.txt", "LGPL-3.0-only.txt", "GPL-3.0-only.txt", "MIT.txt", "Wasmtime.txt",
                "DotNet-AppHost-MIT.txt", "DotNet-AppHost-Notices.txt", "Microsoft.Extensions-MIT.txt")
    assets.update({f"LICENSES/{name}": REPO / "LICENSES" / name for name in licenses})
    if args.asset_directory:
        suffix = pinned[1:-1].partition("-")[2]
        if not suffix:
            parser.error("prepared ZIP names require a prerelease suffix")
        for component in ("kernel", "postgres", "redis"):
            name = f"leansteady-aspire-{suffix}-{component}.zip"
            asset = args.asset_directory / name
            if not asset.is_file():
                parser.error(f"missing prepared asset {asset}")
            assets[f"assets/{name}"] = asset
    for source in args.source:
        name = f"compliance/{source.name}"
        if not source.is_file() or name in assets:
            parser.error(f"missing or duplicate source or notice file {source}")
        assets[name] = source
    args.output_directory.mkdir(parents=True, exist_ok=True)
    destination = args.output_directory / f"{args.package.stem}.consumer.zip"
    checksums = []
    with ZipFile(destination, "x") as archive:
        for name, source in sorted(assets.items()):
            with source.open("rb") as stream:
                fingerprint = hashlib.file_digest(stream, "sha256").hexdigest()
                checksums.append(f"{fingerprint}  {name}\n")
                stream.seek(0)
                compressed = source.suffix not in {".nupkg", ".zip", ".gz", ".xz", ".zst"}
                member = zip_entry(name, compressed)
                member.file_size = source.stat().st_size
                with archive.open(member, "w") as entry:
                    shutil.copyfileobj(stream, entry)
        archive.writestr(zip_entry("SHA256SUMS"), "".join(checksums))
    with destination.open("rb") as stream:
        print(f"{hashlib.file_digest(stream, 'sha256').hexdigest()}  {destination}")


if __name__ == "__main__":
    main()
