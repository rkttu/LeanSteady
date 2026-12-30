#!/usr/bin/env python3
"""Select the guest runtime files and write release assets from a preparation directory."""

import argparse
from collections import deque
import gzip
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import posixpath
import struct
import tarfile
import zipfile
import zlib


KERNEL_RELEASE = "v0.3.0-261211-8c60aa6"
KERNEL_INPUT_SHA256 = "00c447f7a6ff672b773d002b7e917982f436cf188a5a858f680d78798e084b69"
REDIS_PACKAGE = "redis-8.8.1-r0.apk"
REDIS_PACKAGE_SHA256 = "5d3b10311fc730fbc3fb60777c772cd8ff761d40baea7d743512af0f09b95254"
ASSET_PREFIX = "leansteady-aspire-alpha.3-"
COMMON_FILES = {
    "bin/busybox", "bin/cat", "bin/sh", "bin/uname", "etc/os-release", "usr/lib/os-release",
    "lib/ld-musl-aarch64.so.1",
}
POSTGRES_FILES = {
    "bin/chown", "bin/grep", "bin/mkdir", "bin/mount", "bin/mv", "bin/rm", "bin/su", "bin/tar",
    "usr/bin/awk", "usr/bin/id", "usr/bin/install",
    "usr/libexec/postgresql18/initdb", "usr/libexec/postgresql18/pg_ctl", "usr/libexec/postgresql18/postgres",
}
POSTGRES_DATA = ("usr/lib/postgresql18/", "usr/share/postgresql18/", "usr/share/zoneinfo/", "usr/share/icu/")


def safe_name(name):
    name = name.removeprefix("./").rstrip("/")
    if not name or name.startswith("/") or "\\" in name or any(part in ("", ".", "..") for part in name.split("/")):
        raise ValueError(f"Invalid tar path: {name!r}")
    return name


def index(tar):
    members = {}
    for entry in tar:
        if entry.isdir() and entry.name in (".", "./"):
            continue
        name = safe_name(entry.name)
        if name in members:
            raise ValueError(f"Duplicate tar path: {name}")
        members[name] = entry
    return members


def elf_libraries(data):
    if not data.startswith(b"\x7fELF"):
        return []
    if data[4:6] != b"\x02\x01" or struct.unpack_from("<H", data, 18)[0] != 183:
        raise ValueError("Expected an AArch64 little-endian ELF file.")
    section_offset, = struct.unpack_from("<Q", data, 40)
    section_size, section_count = struct.unpack_from("<HH", data, 58)
    sections = [
        struct.unpack_from("<IIQQQQIIQQ", data, section_offset + i * section_size)
        for i in range(section_count)
    ]
    needed = []
    for _, section_type, _, _, start, size, strings_index, _, _, _ in sections:
        if section_type != 6:  # SHT_DYNAMIC
            continue
        strings_start = sections[strings_index][4]
        for entry in range(start, start + size, 16):
            tag, value = struct.unpack_from("<qQ", data, entry)
            if tag == 1:  # DT_NEEDED
                name_start = strings_start + value
                name = data[name_start:data.index(b"\0", name_start)].decode("ascii")
                if not name or posixpath.basename(name) != name:
                    raise ValueError(f"Invalid ELF library name: {name!r}")
                needed.append(name)
    return needed


def select_runtime(tar, members, service):
    files = set(COMMON_FILES)
    if service == "redis":
        files.add("usr/bin/redis-server")
    else:
        files.update(POSTGRES_FILES)
        files.update(path for path in members if path.startswith(POSTGRES_DATA))
    pending = deque(files)
    selected = set()
    while pending:
        name = pending.popleft()
        if name in selected:
            continue
        entry = members[name]
        selected.add(name)
        if entry.issym():
            target = posixpath.normpath(posixpath.join(posixpath.dirname(name), entry.linkname)).lstrip("/")
            pending.append(safe_name(target))
        elif entry.islnk():
            pending.append(safe_name(entry.linkname))
        elif entry.isfile():
            with tar.extractfile(entry) as binary:
                header = binary.read(4)
                required = elf_libraries(header + binary.read()) if header == b"\x7fELF" else []
                for library in required:
                    for directory in ("lib", "usr/lib"):
                        candidate = f"{directory}/{library}"
                        if candidate in members:
                            pending.append(candidate)
                            break
                    else:
                        raise ValueError(f"{name} needs missing library {library}")
        elif not entry.isfile() and not entry.isdir():
            raise ValueError(f"Unsupported rootfs entry: {name}")
        selected.update(str(parent) for parent in PurePosixPath(name).parents if str(parent) != ".")
    return sorted(selected)


def package_owners(database, selected):
    owners = []
    unknown = {name for name in selected}
    for package in database.strip().split("\n\n"):
        info = {}
        files = []
        directory = ""
        for line in package.splitlines():
            if len(line) < 2 or line[1] != ":":
                continue
            key, value = line[0], line[2:]
            if key in ("P", "V", "L", "o", "c"):
                info[key] = value
            elif key == "F":
                directory = value
            elif key == "R":
                name = posixpath.join(directory, value)
                if name in unknown:
                    files.append(name)
                    unknown.remove(name)
        if files:
            owners.append({
                "package": info["P"], "version": info["V"], "license": info["L"],
                "origin": info["o"], "aportsCommit": info["c"], "paths": sorted(files),
            })
    return owners, sorted(unknown)


def write_entry(output, name, reader=None, *, size=0, mode=0o755, uid=0, gid=0, kind=tarfile.DIRTYPE, link=""):
    item = tarfile.TarInfo(name)
    item.mode, item.uid, item.gid, item.type = mode, uid, gid, kind
    item.size, item.linkname = size, link
    output.addfile(item, reader)


def write_text(output, name, data):
    content = data.encode("ascii")
    write_entry(output, name, io.BytesIO(content), size=len(content), mode=0o644, kind=tarfile.REGTYPE)


def redis_package_owner(stage):
    package = stage / REDIS_PACKAGE
    if identity(package)["sha256"] != REDIS_PACKAGE_SHA256:
        raise ValueError("Redis APK checksum does not match the pinned input.")
    with gzip.open(package) as stream, tarfile.open(fileobj=stream, mode="r:", ignore_zeros=True) as apk:
        with apk.extractfile(".PKGINFO") as metadata:
            properties = dict(line.split(" = ", 1) for line in metadata.read().decode().splitlines() if " = " in line)
    return {
        "package": properties["pkgname"], "version": properties["pkgver"], "license": properties["license"],
        "origin": properties["origin"], "aportsCommit": properties["commit"], "paths": ["usr/bin/redis-server"],
    }


def write_rootfs(source, target, service):
    with tarfile.open(source) as tar, tarfile.open(target, "w", format=tarfile.USTAR_FORMAT) as output:
        members = index(tar)
        selected = select_runtime(tar, members, service)
        # Account metadata is fixed by the guest runtime. Both passwords are locked.
        users = "root:!:0:0:root:/root:/bin/sh\n"
        groups = "root:!:0:\n"
        if service == "postgres":
            users += "postgres:!:70:70:PostgreSQL:/var/lib/postgresql:/bin/sh\n"
            groups += "postgres:!:70:\n"
        write_text(output, "etc/passwd", users)
        write_text(output, "etc/group", groups)
        write_text(output, "etc/hosts", "127.0.0.1 localhost\n::1 localhost\n")
        for name in selected:
            original = members[name]
            if original.isfile():
                with tar.extractfile(original) as data:
                    write_entry(output, name, data, size=original.size, mode=original.mode, kind=tarfile.REGTYPE)
            else:
                target_name = safe_name(original.linkname) if original.islnk() else original.linkname
                write_entry(output, name, mode=original.mode, kind=original.type, link=target_name)
        with tar.extractfile(members["lib/apk/db/installed"]) as database:
            files = {name for name in selected if not members[name].isdir()}
            owners, unmapped = package_owners(database.read().decode("utf-8"), files)
        busybox = next(owner for owner in owners if "bin/busybox" in owner["paths"])
        for name in unmapped:
            if members[name].issym() and members[name].linkname == "/bin/busybox":
                busybox["paths"].append(name)
            elif name != "usr/bin/redis-server" or service != "redis":
                raise ValueError(f"Missing package attribution for {service}: {name}")
        busybox["paths"].sort()
        if service == "redis":
            owners.append(redis_package_owner(source.parent))
        return owners


def write_template(source, target):
    with tarfile.open(source) as tar, tarfile.open(target, "w", format=tarfile.USTAR_FORMAT) as output:
        members = index(tar)
        if not members["data"].isdir() or not members["data/PG_VERSION"].isfile():
            raise ValueError("Missing PostgreSQL cluster directory or version.")
        for name, entry in sorted(members.items()):
            if (name != "data" and not name.startswith("data/")) or entry.uid != 70 or entry.gid != 70:
                raise ValueError(f"Unexpected template path or owner: {name}")
            if not (entry.isdir() or entry.isfile()) or entry.mode & 0o077:
                raise ValueError(f"Unexpected template entry type or permissions: {name}")
            if name in ("data/postmaster.pid", "data/postmaster.opts", "data/standby.signal", "data/recovery.signal"):
                raise ValueError(f"Template contains runtime state: {name}")
            if entry.isfile():
                with tar.extractfile(entry) as data:
                    write_entry(output, name, data, size=entry.size, mode=entry.mode, uid=70, gid=70,
                                kind=tarfile.REGTYPE)
            else:
                write_entry(output, name, mode=entry.mode, uid=70, gid=70)


def identity(path):
    with path.open("rb") as stream:
        return {"sha256": hashlib.file_digest(stream, "sha256").hexdigest(), "length": path.stat().st_size}


def write_zip(output, asset, sources):
    path = output / f"{ASSET_PREFIX}{asset}.zip"
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for name, source in sorted(sources.items()):
            entry = zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0))
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, source.read_bytes(), compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
    return {
        "id": asset,
        **identity(path),
        "files": [{"path": name, **identity(source)} for name, source in sorted(sources.items())],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("staging", type=Path, help="Output from the .NET prepare command")
    parser.add_argument("output", type=Path, help="New directory for portable release assets")
    args = parser.parse_args()
    stage = args.staging.resolve()
    kernel = stage / KERNEL_RELEASE
    if identity(kernel / "unkernel-up.wasm")["sha256"] != KERNEL_INPUT_SHA256:
        raise ValueError("Official unkernel input checksum does not match the pinned release.")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    rootfs = output / "expanded"
    rootfs.mkdir()
    owners = {}
    for service in ("redis", "postgres"):
        name = f"{service}-rootfs.tar"
        owners[service] = write_rootfs(stage / name, rootfs / name, service)
    write_template(stage / "postgres-template.tar", rootfs / "postgres-template.tar")
    assets = [
        write_zip(output, "kernel", {name: kernel / name for name in ("unkernel-asyncify.wasm", "boot/initrd")}),
        write_zip(output, "redis", {"redis-rootfs.tar": rootfs / "redis-rootfs.tar"}),
        write_zip(output, "postgres", {
            "postgres-rootfs.tar": rootfs / "postgres-rootfs.tar",
            "postgres-template.tar": rootfs / "postgres-template.tar",
        }),
    ]
    (output / "prepared-assets.json").write_text(json.dumps(assets, indent=2) + "\n", encoding="utf-8", newline="\n")
    (output / "rootfs-package-owners.json").write_text(json.dumps(owners, indent=2) + "\n", encoding="utf-8", newline="\n")
    print(f"Built and indexed three ZIPs in {output} (zlib {zlib.ZLIB_RUNTIME_VERSION}).")


if __name__ == "__main__":
    main()
