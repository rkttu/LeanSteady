import gzip
import hashlib
import io
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from layers import LayerError, merge_layers


def entry(name, *, data=b"", kind=tarfile.REGTYPE, link="", mode=0o644, uid=0, gid=0):
    member = tarfile.TarInfo(name)
    member.type = kind
    member.linkname = link
    member.mode = mode
    member.uid = uid
    member.gid = gid
    member.size = len(data)
    return member, io.BytesIO(data)


class LayersTest(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.destination = self.root / "guest.tar"
        self.layer_count = 0

    def make_layer(self, *entries, compressed=True):
        stream = io.BytesIO()
        with tarfile.open(fileobj=stream, mode="w") as archive:
            for member, data in entries:
                archive.addfile(member, data if member.isfile() else None)
        content = stream.getvalue()
        self.layer_count += 1
        path = self.root / f"{self.layer_count}.layer"
        path.write_bytes(gzip.compress(content) if compressed else content)
        return path, "sha256:" + hashlib.sha256(content).hexdigest()

    @patch("layers._MAX_ENTRIES", 4)
    def test_merged_entry_limit_counts_implicit_parents_across_layers(self):
        lower = self.make_layer(entry("a/b/file"))
        upper = self.make_layer(entry("a/b/another"))
        merge_layers((lower, upper), self.destination)
        with tarfile.open(self.destination) as guest:
            self.assertEqual(guest.getnames(), [".", "a", "a/b", "a/b/another", "a/b/file"])
        original = self.destination.read_bytes()
        with self.assertRaisesRegex(LayerError, "merged entry count"):
            merge_layers((lower, self.make_layer(entry("c/d"))), self.destination)
        self.assertEqual(original, self.destination.read_bytes())

    def test_whiteouts_hide_only_lower_entries_and_directory_keeps_metadata(self):
        lower = self.make_layer(
            entry("etc/hidden", data=b"lower"),
            entry("etc/recreated", data=b"lower"),
            entry("etc/visible", data=b"keep"),
            entry("cache/nested/old", data=b"old"),
        )
        upper = self.make_layer(
            entry("etc/recreated", data=b"upper"),
            entry("etc/.wh.hidden"),
            entry("etc/.wh.recreated"),
            entry("cache/new", data=b"new", mode=0o6750, uid=1001, gid=1234),
            entry("cache/.wh..wh..opq"),
            entry("cache", kind=tarfile.DIRTYPE, mode=0o1770, uid=7, gid=9),
            compressed=False,
        )
        merge_layers((lower, upper), self.destination)
        with tarfile.open(self.destination) as guest:
            self.assertEqual(guest.getnames(), [".", "cache", "cache/new", "etc", "etc/recreated", "etc/visible"])
            self.assertEqual(guest.extractfile("etc/recreated").read(), b"upper")
            self.assertEqual(guest.extractfile("etc/visible").read(), b"keep")
            self.assertEqual(guest.extractfile("cache/new").read(), b"new")
            directory = guest.getmember("cache")
            self.assertEqual((directory.mode, directory.uid, directory.gid), (0o1770, 7, 9))
            member = guest.getmember("cache/new")
            self.assertEqual((member.mode, member.uid, member.gid), (0o6750, 1001, 1234))

    def test_hardlinks_keep_inode_after_source_is_replaced_or_removed(self):
        lower = self.make_layer(
            entry("dir/alias-2", kind=tarfile.LNKTYPE, link="./dir/original"),
            entry("dir/original", data=b"old", uid=42),
            entry("dir/alias-1", kind=tarfile.LNKTYPE, link="dir/original"),
            entry("removed", data=b"content"),
            entry("also-kept", kind=tarfile.LNKTYPE, link="removed"),
        )
        upper = self.make_layer(entry("dir/original", data=b"new"), entry(".wh.removed"))
        merge_layers((lower, upper), self.destination)
        with tarfile.open(self.destination) as guest:
            self.assertEqual(guest.extractfile("dir/alias-1").read(), b"old")
            self.assertEqual(guest.getmember("dir/alias-1").uid, 42)
            self.assertEqual(guest.getmember("dir/alias-2").linkname, "dir/alias-1")
            self.assertEqual(guest.extractfile("dir/alias-2").read(), b"old")
            self.assertEqual(guest.extractfile("dir/original").read(), b"new")
            self.assertEqual(guest.extractfile("also-kept").read(), b"content")
            self.assertNotIn("removed", guest.getnames())

    def test_symlink_targets_are_preserved_and_type_changes_remove_children(self):
        lower = self.make_layer(
            entry("replace/old", data=b"old"),
            entry("real", kind=tarfile.SYMTYPE, link="/guest/only"),
        )
        upper = self.make_layer(
            entry("real/file", data=b"new"),
            entry("replace", kind=tarfile.SYMTYPE, link="../guest-only"),
            entry("real", kind=tarfile.DIRTYPE, mode=0o755),
            entry("guest-link", kind=tarfile.SYMTYPE, link="/guest/absolute"),
        )
        merge_layers((lower, upper), self.destination)
        with tarfile.open(self.destination) as guest:
            self.assertEqual(guest.getmember("replace").linkname, "../guest-only")
            self.assertEqual(guest.getmember("guest-link").linkname, "/guest/absolute")
            self.assertEqual(guest.extractfile("real/file").read(), b"new")
            self.assertNotIn("replace/old", guest.getnames())
        self.assertFalse((self.root / "guest").exists())

    def test_does_not_write_through_symlink_ancestor(self):
        outside = self.root / "untouched.txt"
        outside.write_bytes(b"unchanged")
        lower = self.make_layer(entry("escape", kind=tarfile.SYMTYPE, link=str(self.root)))
        upper = self.make_layer(entry("escape/untouched.txt", data=b"changed"))
        self.destination.write_bytes(b"previous archive")
        with self.assertRaisesRegex(LayerError, "non-directory parent"):
            merge_layers((lower, upper), self.destination)
        self.assertEqual(outside.read_bytes(), b"unchanged")
        self.assertEqual(self.destination.read_bytes(), b"previous archive")

    def test_rejects_path_escape_or_collision_and_unsupported_types(self):
        bad_entries = (
            (entry("../escape"), "Invalid member path"),
            (entry("/absolute"), "Invalid member path"),
            (entry("C:/drive"), "Invalid member path"),
            (entry(r"a\..\escape"), "Invalid member path"),
            (entry("busybox.unkernel-import"), "Invalid member path"),
            (entry("alias", kind=tarfile.LNKTYPE, link="../escape"), "Invalid member path"),
            (entry("alias", kind=tarfile.LNKTYPE, link="alias"), "Self-referential hard link"),
            (entry("alias", kind=tarfile.LNKTYPE, link="missing"), "missing target"),
            (entry("bad", kind=tarfile.CHRTYPE), "Unsupported archive entry type"),
            (entry(".wh..."), "Invalid whiteout name"),
        )
        for member, message in bad_entries:
            with self.subTest(member=member[0].name, message=message):
                layer = self.make_layer(member)
                with self.assertRaisesRegex(LayerError, message):
                    merge_layers((layer,), self.destination)
                self.assertFalse(self.destination.exists())
        duplicates = self.make_layer(entry("duplicate"), entry("./duplicate"))
        with self.assertRaisesRegex(LayerError, "Duplicate layer path"):
            merge_layers((duplicates,), self.destination)

    def test_invalid_diff_id_and_bad_gzip_do_not_leave_an_output(self):
        path, diff_id = self.make_layer(entry("data", data=b"tagged"))
        with self.assertRaisesRegex(LayerError, "diff ID mismatch"):
            merge_layers(((path, "sha256:" + "0" * 64),), self.destination)
        self.assertFalse(self.destination.exists())
        path.write_bytes(path.read_bytes()[:-5])
        with self.assertRaises(LayerError):
            merge_layers(((path, diff_id),), self.destination)
        self.assertFalse(self.destination.exists())

    def test_rejects_invalid_tar_terminator_and_oversized_metadata(self):
        path, _ = self.make_layer(entry("valid", data=b"file"), compressed=False)
        content = bytearray(path.read_bytes())
        content[1024] = 1
        path.write_bytes(content)
        diff_id = "sha256:" + hashlib.sha256(content).hexdigest()
        with self.assertRaisesRegex(LayerError, "Missing zero end-of-archive blocks"):
            merge_layers(((path, diff_id),), self.destination)

        member, data = entry("valid", data=b"file")
        member.pax_headers["comment"] = "a" * (1024 * 1024)
        layer = self.make_layer((member, data))
        with self.assertRaisesRegex(LayerError, "oversized or invalid tar metadata header"):
            merge_layers((layer,), self.destination)

    def test_rejects_cycles_and_hardlinks_to_directories(self):
        cyclic = self.make_layer(
            entry("a", kind=tarfile.LNKTYPE, link="b"),
            entry("b", kind=tarfile.LNKTYPE, link="a"),
        )
        with self.assertRaisesRegex(LayerError, "Cyclic hard link"):
            merge_layers((cyclic,), self.destination)
        directory = self.make_layer(
            entry("a", kind=tarfile.DIRTYPE), entry("b", kind=tarfile.LNKTYPE, link="a")
        )
        with self.assertRaisesRegex(LayerError, "does not target a file or symbolic link"):
            merge_layers((directory,), self.destination)


if __name__ == "__main__":
    unittest.main()
