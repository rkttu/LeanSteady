"""Verify services through their LeanSteady loopback forwards."""

import http.client
import json
from pathlib import Path
import socket
import subprocess
import uuid


LOOPBACK = "127.0.0.1"
POSTGRES_PROJECT = Path(__file__).resolve().parent / "PostgresProbe"
POSTGRES_DLL = POSTGRES_PROJECT / "bin" / "Release" / "net10.0" / "PostgresProbe.dll"


class ProbeError(RuntimeError):
    """The forwarded service did not meet the protocol probe's expectations."""


def _require(condition, message):
    if not condition:
        raise ProbeError(message)


def _redis_command(connection, *arguments):
    payload = [f"*{len(arguments)}\r\n".encode("ascii")]
    for argument in arguments:
        value = argument.encode("ascii")
        payload.extend((f"${len(value)}\r\n".encode("ascii"), value, b"\r\n"))
    connection.write(b"".join(payload))
    connection.flush()

    line = connection.readline(4096)
    _require(line.endswith(b"\r\n"), "Redis returned a truncated RESP line.")
    prefix, value = line[:1], line[1:-2]
    if prefix == b"+":
        return value
    if prefix in (b":", b"$"):
        try:
            size = int(value)
        except ValueError as error:
            raise ProbeError("Redis returned an invalid RESP length or integer.") from error
        if prefix == b":":
            return size
        if size == -1:
            return None
        _require(0 <= size <= 65536, "Redis returned an out-of-range RESP bulk length.")
        payload = connection.read(size + 2)
        _require(len(payload) == size + 2 and payload.endswith(b"\r\n"),
                 "Redis returned a truncated RESP bulk value.")
        return payload[:-2]
    if prefix == b"-":
        raise ProbeError("Redis rejected a probe command.")
    raise ProbeError("Redis returned an unsupported RESP value.")


def ready_redis(port, timeout=3):
    with socket.create_connection((LOOPBACK, port), timeout) as sock, sock.makefile("rwb") as connection:
        _require(_redis_command(connection, "PING") == b"PONG", "Redis PING did not return PONG.")
    return {"ping": "PONG"}


def probe_redis(port, timeout=5):
    key = "leansteady-oci-probe:" + uuid.uuid4().hex
    value = uuid.uuid4().hex
    with socket.create_connection((LOOPBACK, port), timeout) as sock, sock.makefile("rwb") as connection:
        _require(_redis_command(connection, "PING") == b"PONG", "Redis PING did not return PONG.")
        _require(_redis_command(connection, "SET", key, value, "NX", "EX", "60") == b"OK",
                 "Redis SET did not create the probe key.")
        try:
            _require(_redis_command(connection, "GET", key) == value.encode("ascii"),
                     "Redis GET did not return the value written by SET.")
        finally:
            _require(_redis_command(connection, "DEL", key) == 1, "Redis DEL did not remove the probe key.")
        info = _redis_command(connection, "INFO", "SERVER")
        _require(isinstance(info, bytes), "Redis INFO SERVER did not return a bulk reply.")
        version = next((line.split(b":", 1)[1] for line in info.splitlines()
                        if line.startswith(b"redis_version:")), b"")
        _require(bool(version), "Redis INFO SERVER did not report a version.")
    return {"ping": "PONG", "setGet": True, "deleted": True, "version": version.decode("ascii")}


def _nginx(port, timeout):
    connection = http.client.HTTPConnection(LOOPBACK, port, timeout=timeout)
    try:
        connection.request("GET", "/", headers={"Connection": "close"})
        response = connection.getresponse()
        _require(response.status == 200, f"Nginx returned HTTP {response.status} for GET /.")
        page = response.read(65537)
        _require(len(page) <= 65536, "Nginx welcome page exceeded the probe limit.")
        expected_title = b"<title>Welcome to nginx!</title>"
        expected_heading = b"<h1>Welcome to nginx!</h1>"
        _require(expected_title in page and expected_heading in page,
                 "Nginx GET / did not contain the default welcome page.")
        return {"httpStatus": response.status, "welcomePage": True,
                "server": response.getheader("Server"), "bodyBytes": len(page)}
    finally:
        connection.close()


def ready_nginx(port, timeout=3):
    return _nginx(port, timeout)


def probe_nginx(port, timeout=5):
    return _nginx(port, timeout)


def build_postgres_probe():
    """Build the repository's pinned Npgsql client before measuring startup."""
    subprocess.run(["dotnet", "build", str(POSTGRES_PROJECT / "PostgresProbe.csproj"),
                    "--configuration", "Release", "--nologo", "--verbosity", "quiet",
                    "-p:RestoreLockedMode=true"], check=True)
    return POSTGRES_DLL


def _postgres(mode, port, password, timeout, user, database):
    _require(POSTGRES_DLL.is_file(), "Run build_postgres_probe before launching the PostgreSQL guest.")
    result = subprocess.run(["dotnet", str(POSTGRES_DLL), mode, str(port), user, database],
                            input=password.encode("utf-8"), capture_output=True, timeout=timeout)
    if result.returncode:
        raise ProbeError(result.stderr.decode("utf-8", errors="replace").strip()
                         or "Npgsql probe exited without reporting an error.")
    return json.loads(result.stdout)


def ready_postgres(port, password, timeout=3, *, user="postgres", database="postgres"):
    return _postgres("ready", port, password, timeout, user, database)


def probe_postgres(port, password, timeout=30, *, user="postgres", database="postgres"):
    return _postgres("full", port, password, timeout, user, database)
