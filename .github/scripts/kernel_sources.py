#!/usr/bin/env python3
"""Package and verify the source accompanying a LeanSteady kernel release."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parents[2]
LOCK = ROOT / ".github/kernel-sources.json"
PROJECT_SOURCE = "sources/leansteady-source.tar"
MANIFEST = "SOURCE-MANIFEST.json"
BUILD_NOTES = "BUILD.md"
NOTES = b"""# LeanSteady kernel bundle source

SOURCE-MANIFEST.json records the binary ZIP's SHA-256 digest, the matching
LeanSteady revision, and the location and digest of each source archive.

- Unpack the pinned unkernel source for the Linux and LLVM patch series, the
  kernel configuration, the emulator and guest tools, and the release build
  instructions in .github/workflows/release.yml. The Linux and LLVM archives
  contain the base trees to which those patch series apply.
- Use the Alpine aports snapshot's main/busybox/APKBUILD and patches with the
  BusyBox source. The source archives include its libc, compiler runtime,
  statically linked utmps and skalibs inputs, and the build headers. Alpine's
  build log records the package's build environment:
  https://build.alpinelinux.org/buildlogs/build-edge-aarch64/main/busybox/busybox-1.37.0-r31.log
- The Zig source contains the libc and runtime sources used to build kwbox
  and kwemu. Vulkan-Headers and libva supply the headers for the guest drivers.
- The LeanSteady snapshot contains src/LeanSteady.Sdk/LeanSteadyBundle.cs,
  which extracts the initramfs and applies the Asyncify transformation. It
  also includes the MIT-licensed asyncify-memory.wat source and its notice.
  Run leansteady --prepare as described in that snapshot's README.md.

The kernel ZIP contains the kernel and base initramfs. Debian and Alpine
distribution images are distributed separately.
"""


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def checksum_path(path):
    return path.with_name(path.name + ".sha256")


def checksum_line(path, sha256):
    return f"{sha256}  {path.name}\n"


def verify_checksum(path):
    sha256 = digest(path)
    if checksum_path(path).read_text(encoding="ascii").strip() != checksum_line(path, sha256).strip():
        raise ValueError(f"SHA-256 checksum mismatch for {path.name}")
    return sha256


def metadata(bundle, lock):
    pin = lock["bundle"]
    revision = git("rev-parse", "HEAD").decode("ascii").strip()
    bundle_hash = verify_checksum(bundle)
    expected = (
        f"unkernel {pin['release']}\n"
        f"https://github.com/pithings/unkernel/tree/{pin['revision']}\n\n"
        f"Input unkernel-up.wasm\nSHA-256 {pin['sha256']}\n"
        f"Binaryen {pin['binaryen']} Asyncify\n"
    )
    with zipfile.ZipFile(bundle) as archive:
        if not archive.read("SOURCES.txt").decode("utf-8").startswith(expected):
            raise ValueError("The binary bundle and kernel source lock reference different inputs")
        adapter = git("show", f"{revision}:src/LeanSteady.Sdk/asyncify-memory.wat")
        if archive.read("sources/asyncify-memory.wat") != adapter:
            raise ValueError("The binary bundle's adapter differs from the LeanSteady source revision")

    project = git("archive", "--format=tar", "--prefix=LeanSteady/", revision)
    manifest = {
        "leansteady_revision": revision,
        "kernel_bundle": {"name": bundle.name, "sha256": bundle_hash},
        "upstream_inputs": pin,
        "archives": {
            PROJECT_SOURCE: {"sha256": hashlib.sha256(project).hexdigest()},
            **{f"sources/{name}": source for name, source in lock["sources"].items()},
        },
    }
    return project, manifest


def manifest_bytes(manifest):
    return (json.dumps(manifest, indent=2, sort_keys=True) + "\n").encode("utf-8")


def download(cache, entry):
    name, source = entry
    if Path(name).name != name:
        raise ValueError(f"Invalid source filename {name}")
    path = cache / name
    if path.is_file() and digest(path) == source["sha256"]:
        return path
    with tempfile.NamedTemporaryFile(dir=cache, prefix=".download-", delete=False) as stream:
        temporary = Path(stream.name)
    try:
        print(f"Downloading {name}", flush=True)
        subprocess.run(
            ["curl", "--fail", "--location", "--silent", "--show-error", "--retry", "3",
             "--connect-timeout", "15", "--max-time", "360", "--output", str(temporary), source["url"]],
            check=True,
        )
        if digest(temporary) != source["sha256"]:
            raise ValueError(f"Source checksum mismatch for {name}")
        temporary.replace(path)
        return path
    finally:
        temporary.unlink(missing_ok=True)


def add_file(archive, name, size, stream):
    info = tarfile.TarInfo(name)
    info.size = size
    info.mode = 0o644
    archive.addfile(info, stream)


def build(bundle, output, cache, lock):
    project, manifest = metadata(bundle, lock)
    cache.mkdir(parents=True, exist_ok=True)
    with ThreadPoolExecutor(max_workers=4) as workers:
        paths = list(workers.map(lambda entry: download(cache, entry), sorted(lock["sources"].items())))

    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=".kernel-sources-", dir=output.parent) as directory:
        temporary = Path(directory) / output.name
        with temporary.open("wb") as stream, gzip.GzipFile(
            filename="", fileobj=stream, mode="wb", mtime=0, compresslevel=1
        ) as compressed, tarfile.open(fileobj=compressed, mode="w|", format=tarfile.USTAR_FORMAT) as archive:
            for name, data in ((MANIFEST, manifest_bytes(manifest)), (BUILD_NOTES, NOTES), (PROJECT_SOURCE, project)):
                add_file(archive, name, len(data), io.BytesIO(data))
            for path in paths:
                with path.open("rb") as source:
                    add_file(archive, f"sources/{path.name}", path.stat().st_size, source)
        checksum_path(temporary).write_text(checksum_line(output, digest(temporary)), encoding="ascii", newline="\n")
        temporary.replace(output)
        checksum_path(temporary).replace(checksum_path(output))
    print(f"Created {output} and {checksum_path(output)}")


def verify(bundle, source_archive, lock):
    verify_checksum(source_archive)
    _, manifest = metadata(bundle, lock)
    expected = {name: source["sha256"] for name, source in manifest["archives"].items()}
    expected[MANIFEST] = hashlib.sha256(manifest_bytes(manifest)).hexdigest()
    expected[BUILD_NOTES] = hashlib.sha256(NOTES).hexdigest()
    with tarfile.open(source_archive, mode="r|gz") as archive:
        for entry in archive:
            checksum = expected.pop(entry.name, None)
            if checksum is None or not entry.isfile():
                raise ValueError(f"Unexpected source archive entry {entry.name}")
            with archive.extractfile(entry) as stream:
                if hashlib.file_digest(stream, "sha256").hexdigest() != checksum:
                    raise ValueError(f"Source archive contents differ for {entry.name}")
    if expected:
        raise ValueError(f"Source archive is missing {', '.join(sorted(expected))}")
    print(f"Verified {source_archive.name} against {bundle.name}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["build", "verify"])
    parser.add_argument("bundle", type=Path)
    parser.add_argument("source_archive", type=Path)
    parser.add_argument("--cache", type=Path, default=Path(".artifacts/kernel-sources/downloads"))
    args = parser.parse_args()
    lock = json.loads(LOCK.read_text(encoding="utf-8"))
    try:
        if args.action == "build":
            build(args.bundle, args.source_archive, args.cache, lock)
        else:
            verify(args.bundle, args.source_archive, lock)
    except (OSError, ValueError, subprocess.CalledProcessError, tarfile.TarError, zipfile.BadZipFile) as error:
        sys.exit(f"Kernel sources: {error}")


if __name__ == "__main__":
    main()
