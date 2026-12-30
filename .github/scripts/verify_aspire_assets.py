"""Verify the packaged runner's asset cache without starting a guest."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from zipfile import ZIP_DEFLATED, ZipFile


def command(runner, cache, assets, service, *, succeeds=True):
    env = {
        **os.environ,
        "LEANSTEADY_ASPIRE_CACHE": str(cache),
        "LEANSTEADY_ASPIRE_ASSET_DIRECTORY": str(assets),
        "PATH": "",
    }
    process = subprocess.run([*runner, "prepare", service], env=env, text=True,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
    if (process.returncode == 0) != succeeds:
        raise RuntimeError(process.stdout or f"Runner exited with code {process.returncode}")
    return process.stdout


def check(condition, reason):
    if not condition:
        raise ValueError(reason)


def name(asset):
    return f"leansteady-aspire-alpha.3-{asset['id']}.zip"


def mutate(path):
    with path.open("r+b") as file:
        original = file.read(1)
        check(original, f"Cannot corrupt empty file {path}")
        file.seek(0)
        file.write(bytes([original[0] ^ 1]))


def verify_files(cache, assets, manifest):
    for asset in manifest:
        filename = name(asset)
        pin = asset["sha256"]
        check(hashlib.sha256((assets / filename).read_bytes()).hexdigest() == pin, f"Invalid test input {filename}")
        check(hashlib.sha256((cache / "archives" / filename).read_bytes()).hexdigest() == pin,
              f"Invalid cache archive {filename}")
        for item in asset["files"]:
            file = cache / asset["id"] / item["path"]
            check(file.stat().st_size == item["length"] and
                  hashlib.sha256(file.read_bytes()).hexdigest() == item["sha256"], f"Invalid file {file}")
    check(not any(cache.rglob(".install-*")), "Preparation left behind a staging directory")


def verify(runner, assets, manifest, base):
    cache = base / "shared empty cache"
    with ThreadPoolExecutor(max_workers=2) as workers:
        tasks = [workers.submit(command, runner, cache, assets, service) for service in ("redis", "postgres")]
        output = "\n".join(task.result() for task in tasks)
    check(output.count("Prepared asset kernel: local archive") == 1, "Shared kernel transferred more than once")
    check(output.count("Prepared asset kernel: reused verified files") == 1, "Shared kernel was not reused")
    verify_files(cache, assets, manifest)

    offline = base / "missing input directory"
    abandoned = cache / "kernel" / ".install-cdf363498bf84daca874440ee42e0c07"
    abandoned.mkdir()
    (abandoned / "partial").write_bytes(b"interrupted")
    output = command(runner, cache, offline, "all")
    check(output.count("reused verified files") == 3, "Warm cache used its asset source")
    check(not abandoned.exists(), "The runner did not remove an interrupted stage under its lock")
    for asset in manifest:
        mutate(cache / asset["id"] / asset["files"][0]["path"])
    output = command(runner, cache, offline, "all")
    check(output.count("cached archive") == 3, "The runner did not repair from all cached ZIPs")
    verify_files(cache, assets, manifest)

    redis = next(asset for asset in manifest if asset["id"] == "redis")
    kernel = next(asset for asset in manifest if asset["id"] == "kernel")
    bad_cache = base / "invalid input cache"
    bad_source = base / "invalid input source"
    bad_source.mkdir()
    shutil.copyfile(assets / name(kernel), bad_source / name(kernel))
    candidate = bad_source / name(redis)
    shutil.copyfile(assets / name(redis), candidate)
    mutate(candidate)
    output = command(runner, bad_cache, bad_source, "redis", succeeds=False)
    check("SHA-256" in output and not (bad_cache / "redis" / "redis-rootfs.tar").exists(),
          "The runner installed a modified ZIP")

    traversal = io.BytesIO()
    with ZipFile(traversal, "w", compression=ZIP_DEFLATED) as archive:
        archive.writestr("../../unexpected-output.txt", "Unexpected output")
    candidate.write_bytes(traversal.getvalue().ljust(redis["length"], b"\0"))
    output = command(runner, bad_cache, bad_source, "redis", succeeds=False)
    check("SHA-256" in output and not any(base.rglob("unexpected-output.txt")),
          "A ZIP with an invalid pin wrote outside the cache")
    check(not any(bad_cache.rglob(".install-*")), "Failed preparation left behind a staging directory")

    mutate(cache / "archives" / name(redis))
    mutate(cache / "redis" / "redis-rootfs.tar")
    command(runner, cache, offline, "redis", succeeds=False)
    output = command(runner, cache, assets, "redis")
    check("Prepared asset redis: local archive" in output, "The runner did not replace the damaged cached ZIP")
    verify_files(cache, assets, manifest)
    return {
        "nodeAndNpmSearchPath": "empty",
        "concurrentRedisAndPostgres": "passed",
        "offlineCacheReuse": "passed",
        "offlineRepairOfAllExtractedAssets": "passed",
        "rejectedIncorrectArchivePinsBeforeExtraction": "passed",
        "interruptedInstallCleanup": "passed",
        "recoveredDamagedArchiveFromOriginal": "passed",
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("nupkg", type=Path)
    parser.add_argument("assets", type=Path)
    parser.add_argument("--rid", required=True)
    args = parser.parse_args()
    dotnet = shutil.which("dotnet")
    check(dotnet is not None, "The .NET executable is required.")

    with tempfile.TemporaryDirectory(prefix="leansteady-asset-check-") as temp:
        base = Path(temp)
        runner = base / "runner"
        runner.mkdir()
        with ZipFile(args.nupkg) as package:
            manifest = json.loads(package.read("prepared-assets.json"))
            prefix = f"tools/{args.rid}/"
            for path in package.namelist():
                if path.startswith(prefix) and not path.endswith("/"):
                    (runner / Path(path).name).write_bytes(package.read(path))
        runner_dll = runner / "LeanSteady.Aspire.Runner.dll"
        check(runner_dll.is_file(), f"No runner found for {args.rid}")
        print(json.dumps(verify([dotnet, str(runner_dll)], args.assets.resolve(), manifest, base), indent=2))


if __name__ == "__main__":
    main()
