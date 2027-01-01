import io
from pathlib import Path
import tarfile
import tempfile
import unittest

from run import check_binary, run_request


class LaunchTests(unittest.TestCase):
    def test_baseline_uses_ordered_arguments_and_image_identity(self):
        config = {"Entrypoint": ["/entrypoint"], "Cmd": ["server", "argument with spaces", ""],
                  "Env": ["PATH=/bin", "EXAMPLE=literal=$value"], "WorkingDir": "/work", "User": "123:456",
                  "StopSignal": "SIGQUIT"}
        request = run_request("nginx", {"config": {"config": config}}, Path("rootfs"), Path("kernel"), 20, None)
        self.assertEqual(request["arguments"], ["/entrypoint", "server", "argument with spaces", ""])
        self.assertEqual(request["environment"], config["Env"])
        self.assertEqual((request["workingDirectory"], request["user"], request["stopSignal"]),
                         ("/work", "123:456", "SIGQUIT"))

    def test_postgres_adjustment_adds_one_environment_entry(self):
        config = {"Cmd": ["postgres"], "Env": ["PGDATA=/data"]}
        image = {"config": {"config": config}}
        args = ("postgres", image, Path("rootfs"), Path("kernel"), 20, "fixture")
        baseline = run_request(*args)
        adjusted = run_request(*args, postgres_auth=True)
        self.assertEqual(adjusted["arguments"], baseline["arguments"])
        self.assertEqual(adjusted["environment"], ["PGDATA=/data", "POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256"])
        self.assertEqual(config["Env"], ["PGDATA=/data"])

    def test_binary_check_rejects_a_host_elf(self):
        with tempfile.TemporaryDirectory() as directory:
            archive = Path(directory) / "image.tar"
            data = b"\x7fELF\x02\x01" + (b"\0" * 12) + b"\x3e\x00"
            with tarfile.open(archive, "w:") as rootfs:
                member = tarfile.TarInfo("bin/server")
                member.size = len(data)
                rootfs.addfile(member, io.BytesIO(data))
            provenance = f"resolved=/bin/server\nmachine=aarch64\n{'0' * 64}  /bin/server\n"
            with self.assertRaisesRegex(RuntimeError, "AArch64"):
                check_binary(archive, [{"name": "provenance", "detail": {"text": provenance}}])


if __name__ == "__main__":
    unittest.main()
