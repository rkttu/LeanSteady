"""Flatten OCI image layers without extracting any member onto the host."""

import gzip
import hashlib
import os
import re
import tarfile
import tempfile
import zlib
from contextlib import ExitStack
from dataclasses import dataclass
from itertools import chain
from pathlib import Path


class LayerError(RuntimeError):
    """A layer could not be represented safely in the guest archive."""


_MAX_EXPANDED_BYTES = 2 * 1024**3
_MAX_ENTRIES = 200_000
_MAX_EXTENDED_HEADER_BYTES = 1024 * 1024
_IMPORT_TOOL = "busybox.unkernel-import"
_EXTENDED_HEADERS = (
    tarfile.GNUTYPE_LONGNAME,
    tarfile.GNUTYPE_LONGLINK,
    tarfile.XHDTYPE,
    tarfile.XGLTYPE,
    tarfile.SOLARIS_XHDTYPE,
)


class _LayerTarInfo(tarfile.TarInfo):
    def _proc_member(self, archive):
        # Check metadata sizes before tarfile reads a GNU/PAX extension.
        if self.type == tarfile.GNUTYPE_SPARSE:
            raise LayerError(f"Unsupported sparse archive entry {self.name!r}")
        if self.type in _EXTENDED_HEADERS and not 0 <= self.size <= _MAX_EXTENDED_HEADER_BYTES:
            raise LayerError("Image contains an oversized or invalid tar metadata header")
        return super()._proc_member(archive)


@dataclass(eq=False)
class _Inode:
    member: tarfile.TarInfo
    archive: tarfile.TarFile | None = None


@dataclass
class _UnresolvedLink:
    target: str


def _path(name):
    if not name or name.startswith("/") or any(c in name for c in "\\:\0\r\n"):
        raise LayerError(f"Invalid member path {name!r}")
    parts = [part for part in name.split("/") if part not in ("", ".")]
    if len(parts) > 128 or any(part in ("..", _IMPORT_TOOL) for part in parts):
        raise LayerError(f"Invalid member path {name!r}")
    return "/".join(parts) if parts else "."


def _directory(path):
    member = tarfile.TarInfo(path)
    member.type = tarfile.DIRTYPE
    member.mode = 0o755
    return _Inode(member)


def _parents(path):
    parts = path.split("/")
    return ("/".join(parts[:depth]) for depth in range(1, len(parts)))


def _remove_children(nodes, path):
    prefix = path + "/"
    for candidate in list(nodes):
        if candidate.startswith(prefix):
            del nodes[candidate]


def _read_layer(archive, nodes, entry_budget):
    additions = {}
    whiteouts = set()
    opaque_directories = set()
    seen = set()
    for member in archive:
        path = _path(member.name)
        if path in seen:
            raise LayerError(f"Duplicate layer path {path!r}")
        seen.add(path)
        if len(seen) > entry_budget:
            raise LayerError("Image exceeds the maximum layer entry count")

        leaf = path.rsplit("/", 1)[-1]
        if leaf.startswith(".wh."):
            if not member.isfile() or member.size != 0:
                raise LayerError(f"Invalid whiteout record {path!r}")
            parent = path.rpartition("/")[0] or "."
            if leaf == ".wh..wh..opq":
                opaque_directories.add(parent)
            else:
                target = leaf[4:]
                if target in ("", ".", "..", _IMPORT_TOOL):
                    raise LayerError(f"Invalid whiteout name {leaf!r}")
                whiteouts.add(f"{parent}/{target}" if parent != "." else target)
            continue

        if path == "." and not member.isdir():
            raise LayerError("The archive root must be a directory")
        if member.sparse is not None or not (member.isfile() or member.isdir() or member.issym() or member.islnk()):
            raise LayerError(f"Unsupported archive entry type for {path!r}")
        if member.size < 0 or (not member.isfile() and member.size != 0):
            raise LayerError(f"Invalid entry size for {path!r}")
        if any(key.startswith(("SCHILY.xattr.", "LIBARCHIVE.xattr.", "SCHILY.acl.")) for key in member.pax_headers):
            raise LayerError(f"Unsupported extended attributes or ACLs for {path!r}")
        if not 0 <= member.uid < 2**32 - 1 or not 0 <= member.gid < 2**32 - 1:
            raise LayerError(f"Invalid UID or GID for {path!r}")
        if member.issym() and (not member.linkname or any(c in member.linkname for c in "\0\r\n")):
            raise LayerError(f"Invalid symbolic link target for {path!r}")
        additions[path] = member

    # tarfile accepts an invalid header after a valid member as the end of
    # the archive. OCI layers are tar streams with zero end-of-archive blocks.
    archive.fileobj.seek(archive.offset)
    if archive.fileobj.read(1024) != bytes(1024):
        raise LayerError("Missing zero end-of-archive blocks")
    while padding := archive.fileobj.read(1024 * 1024):
        if padding.strip(b"\0"):
            raise LayerError("Unexpected data after end-of-archive blocks")

    # OCI whiteouts remove entries from previous layers, even if a new entry
    # bearing the same name precedes its whiteout in this layer.
    if whiteouts or opaque_directories:
        masked_parents = whiteouts | opaque_directories
        for path in list(nodes):
            if path != "." and (
                "." in opaque_directories or path in whiteouts
                or any(parent in masked_parents for parent in _parents(path))
            ):
                del nodes[path]

    for path in additions:
        for parent in _parents(path):
            if parent in additions and not additions[parent].isdir():
                raise LayerError(f"Layer entry {path!r} has a non-directory parent {parent!r}")

    # Apply explicit parent directories first, including replacements for
    # a file or link from a lower layer. No operation follows a member symlink.
    directories = sorted(
        ((path, member) for path, member in additions.items() if member.isdir()),
        key=lambda item: item[0].count("/"),
    )
    other_entries = ((path, member) for path, member in additions.items() if not member.isdir())
    for path, member in chain(directories, other_entries):
        for parent in _parents(path):
            if parent not in nodes:
                nodes[parent] = _directory(parent)
            elif not isinstance(nodes[parent], _Inode) or not nodes[parent].member.isdir():
                raise LayerError(f"Layer entry {path!r} has a non-directory parent {parent!r}")
        if not member.isdir() and isinstance(nodes.get(path), _Inode) and nodes[path].member.isdir():
            _remove_children(nodes, path)
        if member.islnk():
            target = _path(member.linkname)
            if path == target:
                raise LayerError(f"Self-referential hard link {path!r}")
            if isinstance(nodes.get(target), _Inode):
                nodes[path] = _link_inode(path, nodes[target])
            else:
                nodes[path] = _UnresolvedLink(target)
        else:
            nodes[path] = _Inode(member, archive)
        # Implicit parents occupy nodes even though they have no tar records.
        if len(nodes) - 1 > _MAX_ENTRIES:
            raise LayerError("Image exceeds the maximum merged entry count")

    for path, node in nodes.items():
        if isinstance(node, _UnresolvedLink):
            _resolve_link(nodes, path)
    return len(seen)


def _link_inode(path, inode):
    if not (inode.member.isfile() or inode.member.issym()):
        raise LayerError(f"Hard link {path!r} does not target a file or symbolic link")
    return inode


def _resolve_link(nodes, path):
    chain = set()
    current = path
    while isinstance(nodes.get(current), _UnresolvedLink):
        if current in chain:
            raise LayerError(f"Cyclic hard link {path!r}")
        chain.add(current)
        current = nodes[current].target
    if current not in nodes:
        raise LayerError(f"Hard link {path!r} has missing target {current!r}")
    inode = _link_inode(path, nodes[current])
    for name in chain:
        nodes[name] = inode


def _inflate(blob, output, expected_diff_id, byte_budget):
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", expected_diff_id):
        raise LayerError(f"Invalid diff ID {expected_diff_id!r}")

    checksum = hashlib.sha256()
    size = 0
    with ExitStack() as stack:
        source = stack.enter_context(blob.open("rb"))
        if source.peek(2).startswith(b"\x1f\x8b"):
            source = stack.enter_context(gzip.GzipFile(fileobj=source))
        while chunk := source.read(1024 * 1024):
            size += len(chunk)
            if size > byte_budget:
                raise LayerError("Image exceeds the maximum expanded layer size")
            checksum.update(chunk)
            output.write(chunk)

    if "sha256:" + checksum.hexdigest() != expected_diff_id:
        raise LayerError(f"Uncompressed layer diff ID mismatch for {blob.name}")
    output.seek(0)
    return size


def _write_archive(nodes, stream):
    emitted = {}
    with tarfile.open(fileobj=stream, mode="w:", format=tarfile.GNU_FORMAT) as output:
        for path, inode in sorted(nodes.items()):
            original = inode.member
            member = tarfile.TarInfo(path)
            member.mode = original.mode & 0o7777
            member.uid = original.uid
            member.gid = original.gid
            member.mtime = int(original.mtime)
            if inode in emitted:
                member.type = tarfile.LNKTYPE
                member.linkname = emitted[inode]
                output.addfile(member)
            elif original.isfile():
                member.size = original.size
                with inode.archive.extractfile(original) as data:
                    output.addfile(member, data)
                emitted[inode] = path
            else:
                member.type = original.type
                if original.issym():
                    member.linkname = original.linkname
                    emitted[inode] = path
                output.addfile(member)


def merge_layers(layers, destination):
    """Write a guest tar from ordered (blob path, uncompressed diff ID) pairs."""
    destination = Path(destination)
    nodes = {".": _directory(".")}
    remaining_bytes = _MAX_EXPANDED_BYTES
    remaining_entries = _MAX_ENTRIES
    layer_count = 0
    with ExitStack() as stack:
        for blob, diff_id in layers:
            blob = Path(blob)
            try:
                expanded = stack.enter_context(tempfile.TemporaryFile(dir=destination.parent))
                remaining_bytes -= _inflate(blob, expanded, diff_id, remaining_bytes)
                archive = stack.enter_context(tarfile.open(fileobj=expanded, mode="r:", tarinfo=_LayerTarInfo))
                remaining_entries -= _read_layer(archive, nodes, remaining_entries)
            except (LayerError, tarfile.TarError, OSError, EOFError, zlib.error) as exc:
                raise LayerError(f"Layer {layer_count + 1} ({blob.name}): {exc}") from exc
            layer_count += 1
        if not layer_count:
            raise LayerError("Image contains no layers")

        temporary_path = None
        try:
            with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as temporary:
                temporary_path = Path(temporary.name)
                _write_archive(nodes, temporary)
            os.replace(temporary_path, destination)
        finally:
            if temporary_path is not None:
                temporary_path.unlink(missing_ok=True)
