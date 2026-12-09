import argparse
import hashlib
import json
import lzma
import os
from pathlib import Path
import shutil
import subprocess
import sys


SAMPLES = Path(__file__).resolve().parents[2] / "samples"


def prepare_image(distribution, archive):
    if distribution == "arch":
        image = archive.with_name("arch-arm64-rootfs.tar")
        bsdtar = Path(os.environ["SystemRoot"]) / "System32" / "tar.exe" if os.name == "nt" else "bsdtar"
        subprocess.run(
            [
                bsdtar, "--format=gnutar", "-cf", image,
                "--exclude", "./boot", "--exclude", "./usr/lib/firmware", f"@{archive}",
            ],
            check=True,
        )
        return image

    if distribution == "gentoo":
        image = archive.with_suffix("")
        with lzma.open(archive) as source, image.open("wb") as output:
            shutil.copyfileobj(source, output)
        return image

    return archive


def verify_sample(distribution, entry, sample, artifacts):
    command = ["dotnet", "run", "--file", sample, "-c", "Release"]
    subprocess.run([*command, "--", artifacts, "--download"], check=True)

    archive = artifacts / "rootfs" / distribution / entry["fileName"]
    with archive.open("rb") as source:
        checksum = hashlib.file_digest(source, "sha256").hexdigest()
    if checksum != entry["sha256"].lower():
        raise RuntimeError(f"SHA-256 mismatch for {archive}")

    image = prepare_image(distribution, archive)
    result = subprocess.run(
        [*command, "--no-build", "--", artifacts, image],
        stdout=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
    )
    print(result.stdout, end="", flush=True)
    result.check_returncode()
    lines = result.stdout.splitlines()
    if "aarch64" not in lines or not any(line.endswith(" pipe round trip") for line in lines):
        raise RuntimeError("Expected aarch64 and a successful guest command pipe round trip.")


def main():
    parser = argparse.ArgumentParser(description="Download and boot each sample root filesystem.")
    parser.add_argument("artifacts", type=Path, help="Directory containing the prepared kernel bundle")
    artifacts = parser.parse_args().artifacts.resolve()

    catalog = json.loads((SAMPLES / "rootfs.json").read_text(encoding="utf-8-sig"))
    samples = {
        sample.stem.removesuffix("Demo").lower(): sample
        for sample in SAMPLES.glob("*Demo.cs")
        if "#:property UseRootfsCatalog=true" in sample.read_text(encoding="utf-8")
    }
    if not catalog:
        raise SystemExit("The root filesystem catalog is empty.")
    if missing := samples.keys() - catalog.keys():
        raise SystemExit(f"Missing root filesystem catalog entries: {', '.join(sorted(missing))}")

    failures = []
    for distribution, entry in catalog.items():
        print(f"::group::{distribution} rootfs verification", flush=True)
        try:
            sample = samples.get(distribution)
            if sample is None:
                raise RuntimeError(f"No sample file for {distribution}.")
            verify_sample(distribution, entry, sample, artifacts)
        except (OSError, RuntimeError, subprocess.CalledProcessError, lzma.LZMAError) as error:
            print(f"{distribution}: {error}", file=sys.stderr, flush=True)
            failures.append(distribution)
        finally:
            print("::endgroup::", flush=True)

    if failures:
        raise SystemExit(f"Rootfs verification failed for: {', '.join(failures)}")
    print(f"Verified download, SHA-256 and boot for {len(catalog)} root filesystems.")


if __name__ == "__main__":
    main()
