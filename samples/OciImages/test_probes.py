import http.server
from pathlib import Path
import socketserver
import subprocess
import tempfile
import threading
import unittest
from contextlib import contextmanager
from unittest.mock import patch

import probes


@contextmanager
def serve(server_type, handler):
    with server_type(("127.0.0.1", 0), handler) as server:
        thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True)
        thread.start()
        try:
            yield server.server_address[1]
        finally:
            server.shutdown()
            thread.join()


class RedisHandler(socketserver.StreamRequestHandler):
    def handle(self):
        self.request.settimeout(3)
        values = {}
        while first := self.rfile.readline():
            arguments = []
            for _ in range(int(first[1:])):
                count = int(self.rfile.readline()[1:])
                arguments.append(self.rfile.read(count))
                if self.rfile.read(2) != b"\r\n":
                    raise ValueError("Probe sent a malformed RESP argument.")
            match arguments:
                case [b"PING"]:
                    result = b"+PONG\r\n"
                case [b"SET", key, value, b"NX", b"EX", b"60"] if key.startswith(b"leansteady-oci-probe:"):
                    values[key] = value
                    result = b"+OK\r\n"
                case [b"GET", key] if key in values:
                    value = values[key]
                    result = f"${len(value)}\r\n".encode() + value + b"\r\n"
                case [b"DEL", key] if key in values:
                    del values[key]
                    result = b":1\r\n"
                case [b"INFO", b"SERVER"] if not values:
                    result = b"$23\r\nredis_version:fixture\r\n\r\n"
                case _:
                    result = b"-ERR unexpected test request\r\n"
            self.wfile.write(result)


class NginxHandler(http.server.BaseHTTPRequestHandler):
    server_version = "nginx/fixture"
    sys_version = ""
    body = b"<title>Welcome to nginx!</title><h1>Welcome to nginx!</h1>"

    def do_GET(self):
        self.send_response(200 if self.path == "/" else 404)
        self.send_header("Content-Length", str(len(self.body)))
        self.end_headers()
        self.wfile.write(self.body)

    def log_message(self, format, *args):
        pass


class UnrelatedPageHandler(NginxHandler):
    body = b"A different endpoint answered this port."


class ProbeTests(unittest.TestCase):
    def test_redis_loopback_protocol(self):
        with serve(socketserver.TCPServer, RedisHandler) as port:
            self.assertEqual(probes.ready_redis(port), {"ping": "PONG"})
            self.assertEqual(probes.probe_redis(port),
                             {"ping": "PONG", "setGet": True, "deleted": True, "version": "fixture"})

    def test_nginx_loopback_welcome_page(self):
        with serve(http.server.HTTPServer, NginxHandler) as port:
            self.assertEqual(probes.ready_nginx(port)["httpStatus"], 200)
            self.assertTrue(probes.probe_nginx(port)["server"].startswith("nginx/fixture"))

    def test_nginx_rejects_unrelated_http_200(self):
        with serve(http.server.HTTPServer, UnrelatedPageHandler) as port:
            with self.assertRaisesRegex(probes.ProbeError, "default welcome page"):
                probes.probe_nginx(port)

    def test_postgres_passes_password_only_over_stdin(self):
        password = "fixture secret; value\n"
        with tempfile.TemporaryDirectory() as temp:
            dll = Path(temp) / "PostgresProbe.dll"
            dll.touch()
            command = ["dotnet", str(dll), "full", "15432", "role", "db"]
            result = subprocess.CompletedProcess(command, 0, b'{"authenticatedSql": true}', b"")
            with patch.object(probes, "POSTGRES_DLL", dll), patch.object(probes.subprocess, "run", return_value=result) as run:
                self.assertTrue(probes.probe_postgres(15432, password, user="role", database="db")["authenticatedSql"])
                run.assert_called_once_with(command, input=password.encode("utf-8"), capture_output=True, timeout=30)


if __name__ == "__main__":
    unittest.main()
