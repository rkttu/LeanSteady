#!/usr/bin/env python3
"""Gather, bind and verify corresponding source for prepared Aspire guest assets."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import gzip
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys
import tarfile
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parents[2]
LOCK = ROOT / ".github/aspire-source-inputs.json"
MANIFEST = "SOURCE-MANIFEST.json"
SOURCE_HELPERS = [
    ".github/aspire-source-inputs.json",
    ".github/kernel-sources.json",
    ".github/scripts/aspire_sources.py",
    "LICENSE.md",
    "LICENSES/AGPL-3.0-only.txt",
    "LICENSES/GPL-3.0-only.txt",
    "LICENSES/LGPL-3.0-only.txt",
    "LICENSES/MIT.txt",
    "scripts/aspire-assets/PrepareGuestAssets.csproj",
    "scripts/aspire-assets/Program.cs",
    "scripts/aspire-assets/package_assets.py",
    "src/LeanSteady.Sdk/asyncify-memory.wat",
]
APORT_SOURCE = re.compile(r"^\s*([0-9a-f]{128})[ \t]+([^\s]+)[ \t]*$", re.M)
LICENSE_NAME = re.compile(r"^(?:COPYING|COPYRIGHT|LICENSE|LICENCE|NOTICE|THIRD[-_]PARTY)(?:[0-9]+|[._-].*)?$", re.I)


def hash_file(path, algorithm="sha256"):
    with path.open("rb") as source:
        return hashlib.file_digest(source, algorithm).hexdigest()


def json_bytes(value):
    return (json.dumps(value, indent=2, sort_keys=True) + "\n").encode()


def safe_name(name):
    if not name or PurePosixPath(name).name != name or name in {".", ".."} or "\\" in name:
        raise ValueError(f"Invalid filename {name!r}")
    return name


def download(directory, name, url, checksum=None, algorithm="sha256"):
    name = safe_name(name)
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / name
    if path.is_file() and (checksum is None or hash_file(path, algorithm) == checksum):
        return path
    print(f"Fetching {name}", flush=True)
    with tempfile.NamedTemporaryFile(dir=directory, prefix=".source-", delete=False) as temp:
        temporary = Path(temp.name)
    try:
        subprocess.run(
            ["curl", "--fail", "--location", "--silent", "--show-error", "--retry", "2",
             "--connect-timeout", "15", "--max-time", "600", "--output", str(temporary), url],
            check=True,
        )
        if checksum is not None and hash_file(temporary, algorithm) != checksum:
            raise ValueError(f"{algorithm.upper()} mismatch for {name} from {url}")
        temporary.replace(path)
        return path
    finally:
        temporary.unlink(missing_ok=True)


def recipe_files(archive, origin):
    paths = (f"main/{origin}/", f"community/{origin}/")
    files = {}
    with tarfile.open(archive, "r|gz") as snapshot:
        for member in snapshot:
            name = member.name.partition("/")[2]
            if any(name.startswith(path) for path in paths) and member.isfile():
                files[name] = snapshot.extractfile(member).read()
    matches = [name for name in files if name.endswith("/APKBUILD")]
    if len(matches) != 1:
        raise ValueError(f"Expected one recipe for {origin} in {archive.name}, got {matches}")
    directory = matches[0].removesuffix("/APKBUILD")
    return directory, {name.removeprefix(directory + "/"): data for name, data in files.items()}


def source_urls(branch, filename):
    mirrors = {
        "abuild-3.17.0.tar.gz":
            "https://gitlab.alpinelinux.org/alpine/abuild/-/archive/3.17.0/abuild-3.17.0.tar.gz",
        "abuild-3.18.0.tar.gz":
            "https://gitlab.alpinelinux.org/alpine/abuild/-/archive/3.18.0/abuild-3.18.0.tar.gz",
        "fortify-headers-1.1.tar.gz": "https://dl.2f30.org/releases/fortify-headers-1.1.tar.gz",
        "gcc-15.2.0.tar.xz": "https://gcc.gnu.org/pub/gcc/releases/gcc-15.2.0/gcc-15.2.0.tar.xz",
        "liburing-2.15.tar.gz": "https://codeload.github.com/axboe/liburing/tar.gz/refs/tags/liburing-2.15",
        "linux-7.0.tar.xz": "https://cdn.kernel.org/pub/linux/kernel/v7.x/linux-7.0.tar.xz",
        "linux-7.2.tar.xz": "https://cdn.kernel.org/pub/linux/kernel/v7.x/linux-7.2.tar.xz",
        "musl-1.2.6.tar.gz": "https://musl.libc.org/releases/musl-1.2.6.tar.gz",
        "patch-7.2.1.patch.xz": "https://cdn.kernel.org/pub/linux/kernel/v7.x/patch-7.2.1.xz",
        "postgresql-18.7.tar.bz2": "https://ftp.postgresql.org/pub/source/v18.7/postgresql-18.7.tar.bz2",
        "postgresql-19.0.tar.bz2": "https://ftp.postgresql.org/pub/source/v19.0/postgresql-19.0.tar.bz2",
        "redis-8.8.1.tar.gz": "https://download.redis.io/releases/redis-8.8.1.tar.gz",
        "skalibs-2.15.0.0.tar.gz": "https://skarnet.org/software/skalibs/skalibs-2.15.0.0.tar.gz",
        "skalibs-2.16.0.0.tar.gz": "https://skarnet.org/software/skalibs/skalibs-2.16.0.0.tar.gz",
        "utmps-0.1.3.3.tar.gz": "https://skarnet.org/software/utmps/utmps-0.1.3.3.tar.gz",
        "utmps-0.1.3.4.tar.gz": "https://skarnet.org/software/utmps/utmps-0.1.3.4.tar.gz",
    }
    yield f"https://distfiles.alpinelinux.org/distfiles/v{branch}/{filename}"
    if filename in mirrors:
        yield mirrors[filename]


def aports_url(revision):
    return f"https://codeload.github.com/alpinelinux/aports/tar.gz/{revision}"


def alpine_source(cache, branch, origin, revision, snapshot):
    recipe, files = recipe_files(snapshot, origin)
    folder = f"alpine/v{branch}/{origin}"
    entries = {f"{folder}/recipe/{name}": data for name, data in files.items()}
    upstream = {}
    for expected, filename in APORT_SOURCE.findall(files["APKBUILD"].decode()):
        if filename in files:
            if hashlib.sha512(files[filename]).hexdigest() != expected:
                raise ValueError(f"Source checksum mismatch for {recipe}/{filename}")
            continue
        for url in source_urls(branch, safe_name(filename)):
            try:
                source = download(cache / "distfiles" / expected[:16], filename, url, expected, "sha512")
                upstream[f"{folder}/source/{filename}"] = {"url": url, "sha512": expected}
                entries[f"{folder}/source/{filename}"] = source
                break
            except (subprocess.CalledProcessError, ValueError):
                last_url = url
        else:
            raise ValueError(f"Could not verify Alpine source {filename} from {last_url}")
    record = {
        "aportsRevision": revision,
        "recipe": recipe,
        "snapshotUrl": aports_url(revision),
        "upstream": upstream,
    }
    return entries, record


def notice_entries(name, archive):
    if not name.startswith(("alpine/", "kernel/")) or "/recipe/" in name:
        return {}
    prefix = name.rsplit("/source/", 1)[0] if name.startswith("alpine/") else name
    matches = {}

    def keep(member, size):
        path = PurePosixPath(member)
        return (
            size <= 1024 * 1024 and not path.is_absolute() and ".." not in path.parts
            and (LICENSE_NAME.fullmatch(path.name) or path.name in {"README", "Legal.txt"})
            and (len(path.parts) <= 3 or ("deps" in path.parts and len(path.parts) <= 5))
        )

    if zipfile.is_zipfile(archive):
        with zipfile.ZipFile(archive) as sources:
            for member in sources.infolist():
                if not member.is_dir() and keep(member.filename, member.file_size):
                    matches[f"notices/{prefix}/{member.filename}"] = sources.read(member)
    elif any(name.endswith(suffix) for suffix in (".tar.gz", ".tar.xz", ".tar.bz2", ".tgz")):
        with tarfile.open(archive, "r|*") as sources:
            for member in sources:
                if member.isfile() and keep(member.name, member.size):
                    matches[f"notices/{prefix}/{member.name}"] = sources.extractfile(member).read()
    return matches


def source_inputs(kind, inventory, cache, lock):
    sources = {}
    records = {}
    if kind == "kernel":
        branch = lock["kernelAlpineRelease"]
        recipes = lock["kernelAlpineRecipes"]
        old = json.loads((ROOT / ".github/kernel-sources.json").read_bytes())["sources"]
        direct = lock["kernelSourceFiles"] | {name: old[name] for name in lock["sharedKernelSources"]}
        pin = lock["kernelBusyBoxBuildLog"]
        log = download(cache, "busybox-1.37.0-r32.build.log", pin["url"], pin["sha256"])
        sources["kernel/busybox-1.37.0-r32.build.log"] = log
    else:
        branch = lock["guestAlpineRelease"]
        packages = json.loads(inventory.read_bytes())
        recipes = lock["guestBusyBoxRecipes"].copy()
        for service in ("redis", "postgres"):
            for package in packages[service]:
                revision = recipes.setdefault(package["origin"], package["aportsCommit"])
                if revision != package["aportsCommit"]:
                    raise ValueError(f"Conflicting origins in rootfs inventory for {package['origin']}")
        sources["rootfs-package-owners.json"] = inventory
        pin = lock["guestBusyBoxBuildLog"]
        log = download(cache, "busybox-1.38.0-r9.build.log", pin["url"], pin["sha256"])
        sources["alpine/v3.25/busybox/busybox-1.38.0-r9.build.log"] = log
        direct = {}
    with ThreadPoolExecutor(max_workers=8) as pool:
        direct_jobs = {
            name: pool.submit(download, cache / "kernel", name, source["url"], source["sha256"])
            for name, source in direct.items()
        }
        snapshots = {
            revision: pool.submit(download, cache / "aports", revision + ".tar.gz", aports_url(revision))
            for revision in sorted(set(recipes.values()))
        }
        recipe_jobs = {
            origin: pool.submit(alpine_source, cache, branch, origin, revision, snapshots[revision].result())
            for origin, revision in recipes.items()
        }
        for name, job in direct_jobs.items():
            sources[f"kernel/{name}"] = job.result()
        for origin, job in recipe_jobs.items():
            entries, records[origin] = job.result()
            sources.update(entries)
    return sources, records, direct


def add_tar_file(archive, name, content):
    metadata = tarfile.TarInfo(name)
    metadata.mode = 0o644
    if isinstance(content, Path):
        metadata.size = content.stat().st_size
        with content.open("rb") as stream:
            archive.addfile(metadata, stream)
    else:
        metadata.size = len(content)
        archive.addfile(metadata, io.BytesIO(content))


def build(kind, output, binaries, inventory, cache, lock):
    sources, recipes, upstream = source_inputs(kind, inventory, cache, lock)
    if not binaries:
        return
    expected = {"kernel": {"kernel"}, "guests": {"redis", "postgres"}}[kind]
    actual = {path.stem.rsplit("-", 1)[-1] for path in binaries}
    if actual != expected or len(actual) != len(binaries):
        raise ValueError(f"Expected prepared ZIPs for {', '.join(sorted(expected))}")
    for name, file in list(sources.items()):
        if isinstance(file, Path):
            sources.update(notice_entries(name, file))
    sources["DISTRIBUTION.md"] = (Path(__file__).with_name("aspire-source-distribution.md")).read_bytes()
    for path in SOURCE_HELPERS:
        sources[f"leansteady/{path}"] = ROOT / path
    manifest = {
        "kind": kind,
        "binaries": {path.name: {"sha256": hash_file(path)} for path in binaries},
        "kernelRelease": lock["kernelRelease"],
        "kernelRevision": lock["kernelRevision"],
        "officialKernelSha256": lock["officialKernelSha256"],
        "kernelSourceUrls": upstream,
        "alpineSources": recipes,
        "files": {
            name: hash_file(source) if isinstance(source, Path) else hashlib.sha256(source).hexdigest()
            for name, source in sources.items()
        },
    }
    sources[MANIFEST] = json_bytes(manifest)
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as directory:
        temporary = Path(directory) / output.name
        with temporary.open("wb") as stream, gzip.GzipFile(
            fileobj=stream, filename="", mode="wb", mtime=0, compresslevel=1
        ) as compressed, tarfile.open(fileobj=compressed, mode="w|") as archive:
            for name, content in sorted(sources.items()):
                add_tar_file(archive, name, content)
        temporary.replace(output)
    print(f"{hash_file(output)}  {output.name}")


def verify(kind, output, binaries):
    with tarfile.open(output, "r:gz") as archive:
        manifest = json.load(archive.extractfile(MANIFEST))
        if manifest["kind"] != kind:
            raise ValueError(f"Expected source archive kind {kind}, found {manifest['kind']}")
        if {path.name: {"sha256": hash_file(path)} for path in binaries} != manifest["binaries"]:
            raise ValueError("Prepared binaries differ from the accompanying source manifest")
    expected = manifest["files"].copy()
    manifest_digest = hashlib.sha256(json_bytes(manifest)).hexdigest()
    expected[MANIFEST] = manifest_digest
    with tarfile.open(output, "r|gz") as archive:
        for item in archive:
            checksum = expected.pop(item.name, None)
            if not item.isfile() or not checksum:
                raise ValueError(f"Unexpected source entry {item.name}")
            with archive.extractfile(item) as source:
                if hashlib.file_digest(source, "sha256").hexdigest() != checksum:
                    raise ValueError(f"Source file does not match the manifest: {item.name}")
    if expected:
        raise ValueError(f"Missing source entries: {', '.join(sorted(expected))}")
    print(f"Verified {output.name} and {', '.join(sorted(manifest['binaries']))}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("build", "fetch", "verify"))
    parser.add_argument("kind", choices=("kernel", "guests"))
    parser.add_argument("output", type=Path)
    parser.add_argument("binaries", type=Path, nargs="*")
    parser.add_argument("--inventory", type=Path)
    parser.add_argument("--cache", type=Path, default=Path(".artifacts/aspire-alpha.3/compliance/cache"))
    args = parser.parse_args()
    if args.action != "fetch" and not args.binaries:
        parser.error("specify the matching prepared ZIPs to build or verify the source archive")
    if args.action == "fetch" and args.binaries:
        parser.error("use build to attach the source archive to prepared ZIPs")
    if args.kind == "guests" and args.action != "verify" and args.inventory is None:
        parser.error("pass --inventory with the rootfs package owner manifest")
    try:
        if args.action == "verify":
            verify(args.kind, args.output, args.binaries)
        else:
            lock = json.loads(LOCK.read_bytes())
            build(args.kind, args.output, args.binaries, args.inventory, args.cache, lock)
    except (OSError, ValueError, subprocess.CalledProcessError, tarfile.TarError, zipfile.BadZipFile) as error:
        sys.exit(f"Aspire sources: {error}")


if __name__ == "__main__":
    main()
