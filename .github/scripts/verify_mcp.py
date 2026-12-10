"""Verify the CLI's MCP transport and guest tools through a real client pipe."""

import argparse
import base64
import json
from pathlib import Path
from queue import Queue
import subprocess
from tempfile import TemporaryFile
from threading import Thread


def verify(executable, bundle, rootfs, expected_os):
    command = [str(executable.resolve()), "--mcp"]
    if rootfs:
        command.extend(["--rootfs", str(rootfs.resolve())])
    command.append(str(bundle.resolve()))

    with TemporaryFile() as log, subprocess.Popen(
        command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=log
    ) as server:
        messages = Queue()

        def read_stdout():
            for line in server.stdout:
                messages.put(line)
            messages.put(b"")

        reader = Thread(target=read_stdout, daemon=True)
        reader.start()
        request_id = 0

        def send(method, params, *, notification=False):
            nonlocal request_id
            message = {"jsonrpc": "2.0", "method": method, "params": params}
            if not notification:
                request_id += 1
                message["id"] = request_id
            server.stdin.write(json.dumps(message).encode("utf-8") + b"\n")
            server.stdin.flush()
            if notification:
                return None
            reply = json.loads(messages.get(timeout=150))
            assert reply.get("id") == request_id, reply
            assert reply.get("jsonrpc") == "2.0", reply
            return reply["result"]

        def call(name, arguments=None, *, is_error=False):
            result = send("tools/call", {"name": name, "arguments": arguments or {}})
            assert result.get("isError", False) is is_error, (name, result)
            assert result["content"][0]["type"] == "text", result
            return result.get("structuredContent")

        try:
            initialized = send("initialize", {
                "protocolVersion": "2025-11-25",
                "capabilities": {},
                "clientInfo": {"name": "leansteady-verifier", "version": "1"},
            })
            assert initialized["serverInfo"]["name"] == "leansteady", initialized
            assert initialized["protocolVersion"] == "2025-11-25", initialized
            assert "tools" in initialized["capabilities"], initialized
            send("notifications/initialized", {}, notification=True)
            assert {tool["name"] for tool in send("tools/list", {})["tools"]} == {
                "guest_boot", "guest_run", "guest_read_file", "guest_write_file", "guest_shutdown"
            }
            call("guest_run", {"executable": "/bin/uname"}, is_error=True)
            assert call("guest_boot")["running"]
            command_result = call("guest_run", {"executable": "/bin/uname", "arguments": ["-m"]})
            assert command_result["exitCode"] == 0 and command_result["stdout"].strip() == "aarch64", command_result
            if expected_os:
                os_release = call("guest_read_file", {"path": "/etc/os-release"})["content"]
                assert f"ID={expected_os}" in os_release.splitlines(), os_release
            pipe = call("guest_run", {
                "executable": "/bin/sh",
                "arguments": ["-c", "cat; printf 'guest error' >&2; exit 7"],
                "stdin": "MCP pipe round trip\n",
            }, is_error=True)
            assert (pipe["exitCode"], pipe["stdout"], pipe["stderr"]) == (7, "MCP pipe round trip\n", "guest error"), pipe
            path = "/tmp/leansteady-mcp"
            data = base64.b64encode(b"LeanSteady\x00\xff").decode("ascii")
            assert call("guest_write_file", {"path": path, "content": data, "encoding": "base64"})["bytesWritten"] == 12
            assert call("guest_boot")["running"]
            assert call("guest_read_file", {"path": path, "encoding": "base64"})["content"] == data
            call("guest_read_file", {"path": path}, is_error=True)
            call("guest_write_file", {"path": path, "content": "%%%", "encoding": "base64"}, is_error=True)
            call("guest_read_file", {"path": "relative"}, is_error=True)
            large = call("guest_run", {
                "executable": "/bin/sh",
                "arguments": ["-c", "head -c 65537 /dev/zero > /tmp/leansteady-large && cat /tmp/leansteady-large"],
            })
            assert large["stdoutTruncated"] and len(large["stdout"]) == 65536
            call("guest_read_file", {"path": "/tmp/leansteady-large"}, is_error=True)
            assert not call("guest_shutdown")["running"]
            assert call("guest_boot")["running"]
            call("guest_read_file", {"path": path}, is_error=True)

            server.stdin.close()
            assert server.wait(timeout=15) == 0, server.returncode
            assert messages.get(timeout=5) == b"", "Unexpected output after the last MCP response"
            print("MCP initialization, guest boot, command pipes, binary files, shutdown, and disconnect passed.")
        except BaseException:
            server.kill()
            server.wait(timeout=15)
            log.seek(0)
            print(log.read().decode("utf-8", errors="replace")[-6000:])
            raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=Path)
    parser.add_argument("bundle", type=Path)
    parser.add_argument("--rootfs", type=Path)
    parser.add_argument("--expect-os", help="Expected ID from the guest's /etc/os-release")
    args = parser.parse_args()
    verify(args.executable, args.bundle, args.rootfs, args.expect_os)
