"""Prepare and verify the pinned Docker Official Images in LeanSteady."""

import argparse
import hashlib
import http.client
import json
from pathlib import Path
from queue import Empty, Queue
import re
import secrets
import socket
import subprocess
import sys
import tarfile
from threading import Thread
import time

import probes
from layers import merge_layers


SAMPLE = Path(__file__).resolve().parent
REPO = SAMPLE.parent.parent
DEFAULT_WORK = REPO / ".artifacts" / "oci-poc"
HOST = SAMPLE / "Host"
HOST_DLL = HOST / "bin" / "Release" / "net10.0" / "Host.dll"
SERVICES = {"redis": 512, "nginx": 384, "postgres": 1024}
PROBE_FAILURES = (OSError, http.client.HTTPException, probes.ProbeError, subprocess.TimeoutExpired)


def run_request(service, image, archive, kernel, timeout, password, redis_shutdown=False, postgres_auth=False):
    config = image["config"]["config"]
    environment = list(config.get("Env") or [])
    if postgres_auth and service == "postgres":
        if any(item.startswith("POSTGRES_INITDB_ARGS=") for item in environment):
            raise ValueError("This pin already defines POSTGRES_INITDB_ARGS. Review before adding host authentication.")
        environment.append("POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256")
    return {
        "service": service,
        "archive": str(archive),
        "kernelDirectory": str(kernel),
        "memoryMiB": SERVICES[service],
        "timeoutSeconds": timeout,
        "arguments": (config.get("Entrypoint") or []) + (config.get("Cmd") or []),
        "environment": environment,
        "workingDirectory": config.get("WorkingDir") or "/",
        "user": config.get("User") or "",
        "stopSignal": config.get("StopSignal") or "SIGTERM",
        "password": password,
        "redisShutdownCommand": redis_shutdown and service == "redis",
    }


def prepare_archive(service, image, work):
    # Rebuild from verified blobs each time; the derived tar is not a trust anchor.
    archive = work / f"{service}-rootfs.tar"
    started = time.perf_counter()
    merge_layers(zip(image["layers"], image["diff_ids"], strict=True), archive)
    return archive, {"mergeSeconds": round(time.perf_counter() - started, 3), "archiveBytes": archive.stat().st_size}


def check_binary(archive, events):
    provenance = next(event["detail"]["text"] for event in events if event["name"] == "provenance")
    lines = provenance.splitlines()
    resolved = next(line.removeprefix("resolved=") for line in lines if line.startswith("resolved="))
    checksum = re.search(r"^([0-9a-f]{64})  " + re.escape(resolved) + "$", provenance, re.MULTILINE)
    if not resolved.startswith("/") or checksum is None:
        raise RuntimeError("The guest provenance command did not report a resolved path and SHA-256.")
    guest_hash = checksum[1]
    with tarfile.open(archive, "r:") as rootfs:
        member = rootfs.extractfile(resolved.lstrip("/"))
        if member is None:
            raise RuntimeError("The resolved service binary is missing from the merged archive.")
        with member:
            header = member.read(20)
            if header[:6] != b"\x7fELF\x02\x01" or header[18:20] != b"\xb7\x00":
                raise RuntimeError("The archive service binary is not an AArch64 ELF64 executable.")
            digest = hashlib.sha256(header)
            for chunk in iter(lambda: member.read(1024 * 1024), b""):
                digest.update(chunk)
    if digest.hexdigest() != guest_hash or "machine=aarch64" not in lines:
        raise RuntimeError("The guest executable does not match the verified image archive.")
    return {"path": resolved, "sha256": guest_hash, "architecture": "AArch64 ELF64"}


def wait_port_closed(port):
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=1):
            return False
    except ConnectionRefusedError:
        return True
    except TimeoutError:
        if sys.platform == "win32":
            active = subprocess.run(["netstat", "-ano", "-p", "tcp"], capture_output=True, text=True,
                                    errors="replace", check=True, timeout=5)
            return not any(fields[1:3] == [f"127.0.0.1:{port}", "0.0.0.0:0"]
                           for fields in map(str.split, active.stdout.splitlines()) if len(fields) == 5)
        return False


def run_service(service, image, archive, kernel, timeout, log, redis_shutdown=False, postgres_auth=False):
    password = secrets.token_hex(24) if service == "postgres" else None
    request = run_request(service, image, archive, kernel, timeout, password, redis_shutdown, postgres_auth)
    display = {key: value for key, value in request.items() if key not in ("password", "archive", "kernelDirectory")}
    display["injectedEnvironmentNames"] = ["POSTGRES_PASSWORD"] if password else []
    if postgres_auth and service == "postgres":
        display["injectedEnvironmentNames"].append("POSTGRES_INITDB_ARGS")
    result = {"launch": display, "events": []}
    messages = Queue()

    def redact(text):
        return text.replace(password, "[redacted]") if password else text

    def read_events(source):
        try:
            for line in source:
                messages.put(json.loads(redact(line)))
        except (ValueError, OSError) as error:
            messages.put({"name": "protocol-error", "detail": str(error)})
        finally:
            messages.put({"name": "eof"})

    def read_log(source):
        with log.open("w", encoding="utf-8") as target:
            for line in source:
                target.write(redact(line))
                target.flush()

    start = time.perf_counter()
    process = subprocess.Popen(["dotnet", str(HOST_DLL)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, encoding="utf-8", errors="replace", bufsize=1)
    readers = [Thread(target=read_events, args=(process.stdout,)), Thread(target=read_log, args=(process.stderr,))]
    for reader in readers:
        reader.start()

    def consume(event):
        if event["name"] != "eof":
            result["events"].append(event)
        return event["name"]

    port = None
    try:
        process.stdin.write(json.dumps(request) + "\n")
        process.stdin.flush()
        deadline = start + timeout
        while port is None and time.perf_counter() < deadline:
            event = messages.get(timeout=max(0, deadline - time.perf_counter()))
            name = consume(event)
            if name == "forward":
                port = result["hostPort"] = event["detail"]["port"]
            elif name in ("eof", "protocol-error"):
                raise RuntimeError("The LeanSteady host stopped before creating the forward.")
        if port is None:
            raise TimeoutError("LeanSteady did not create the forward before the deadline.")

        args = (port, password) if password else (port,)
        ready = getattr(probes, f"ready_{service}")
        last_error = "No protocol reply."
        while time.perf_counter() < deadline and process.poll() is None:
            try:
                result["readiness"] = ready(*args)
                result["readySeconds"] = round(time.perf_counter() - start, 3)
                break
            except PROBE_FAILURES as error:
                last_error = redact(str(error))
                time.sleep(0.35)
        else:
            raise RuntimeError(f"Service did not reach protocol readiness: {last_error}")

        result["check"] = getattr(probes, f"probe_{service}")(*args)
        result["binary"] = check_binary(archive, result["events"])
        if service == "postgres" and not result["check"]["authenticatedSql"]:
            raise RuntimeError("PostgreSQL accepted an incorrect password on guest loopback.")
    except (RuntimeError, OSError, http.client.HTTPException, subprocess.TimeoutExpired, Empty) as error:
        result["failure"] = redact(str(error)) or "The host did not reply before the startup deadline."
    finally:
        shutdown_start = time.perf_counter()
        if process.poll() is None:
            try:
                process.stdin.write("stop\n")
                process.stdin.flush()
            except OSError:
                pass
        try:
            process.stdin.close()
        except OSError:
            pass
        try:
            process.wait(timeout=35)
        except subprocess.TimeoutExpired:
            result["forcedHostKill"] = True
            process.kill()
            process.wait()
        for reader in readers:
            reader.join()
        while not messages.empty():
            consume(messages.get_nowait())
        process.stdout.close()
        process.stderr.close()
        result["hostExit"] = process.returncode
        result["shutdownSeconds"] = round(time.perf_counter() - shutdown_start, 3)
        if port is not None:
            try:
                result["portClosed"] = wait_port_closed(port)
            except (OSError, subprocess.SubprocessError) as error:
                result["portCheckError"] = str(error)
        for field in ("peakWorkingSetBytes", "privateBytes"):
            result[field] = max((event.get(field, 0) for event in result["events"]), default=0)
    result["passed"] = ("check" in result and "binary" in result and "failure" not in result and
                        result["hostExit"] == 0 and result.get("portClosed") is True and
                        any(event["name"] == "session-disposed" for event in result["events"]) and
                        not any(event["name"] == "redis-stop-failed" for event in result["events"]))
    return result


def main():
    from registry import prepare_images

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("prepare", "verify"))
    parser.add_argument("services", nargs="*", choices=(*SERVICES, "all"), default=None)
    parser.add_argument("--work", type=Path, default=DEFAULT_WORK)
    parser.add_argument("--kernel", type=Path)
    parser.add_argument("--offline", action="store_true", help="Require all pinned registry objects in the verified cache")
    parser.add_argument("--redis-shutdown-command", action="store_true",
                        help="Use Redis SHUTDOWN NOSAVE NOW for the ephemeral Redis guest")
    parser.add_argument("--postgres-scram", action="store_true",
                        help="Initialize PostgreSQL with password authentication for all TCP clients")
    parser.add_argument("--timeout", type=int, default=300, help="Per-service startup timeout in seconds")
    options = parser.parse_args()
    services = list(SERVICES) if not options.services or "all" in options.services else list(dict.fromkeys(options.services))
    work = options.work.resolve()
    suffix = "-adjusted" if options.redis_shutdown_command or options.postgres_scram else ""
    kernel = (options.kernel or work / "kernel").resolve()
    work.mkdir(parents=True, exist_ok=True)
    if options.action == "verify":
        if not (kernel / "boot" / "initrd").is_file() or not (kernel / "unkernel-asyncify.wasm").is_file():
            parser.error("Prepare the official kernel with LeanSteady.Cli --prepare or supply --kernel.")
        if options.timeout < 1:
            parser.error("--timeout must be positive.")
        subprocess.run(["dotnet", "build", str(HOST / "Host.csproj"), "-c", "Release", "--nologo", "-v", "quiet"], check=True)
        if "postgres" in services:
            probes.build_postgres_probe()

    evidence = {}
    for service in services:
        started = time.perf_counter()
        image = prepare_images([service], work / "registry", SAMPLE / "pins.json", offline=options.offline)[service]
        preparation = {"registrySeconds": round(time.perf_counter() - started, 3)}
        preparation.update({name: image[name] for name in ("manifest_digest", "index_digest", "cache_hits", "downloads")})
        archive, archive_info = prepare_archive(service, image, work)
        preparation.update(archive_info)
        item = evidence[service] = {"preparation": preparation}
        if options.action == "verify":
            item["verification"] = run_service(service, image, archive, kernel, options.timeout,
                                               work / f"{service}{suffix}.log", options.redis_shutdown_command,
                                               options.postgres_scram)
        print(json.dumps({service: item}), flush=True)
    (work / f"{options.action}{suffix}.json").write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
    return int(options.action == "verify" and not all(item["verification"]["passed"] for item in evidence.values()))


if __name__ == "__main__":
    sys.exit(main())
