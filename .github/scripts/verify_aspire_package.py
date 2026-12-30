import argparse
import hashlib
import json
from pathlib import Path
import struct
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile


RUNNER = "LeanSteady.Aspire.Runner"
WASMTIME_VERSION = "50.0.1"
WASMTIME_MANAGED = "lib/net10.0/Wasmtime.Dotnet.dll"
PLATFORMS = {
    "win-x64": ("PE", 0x8664, "wasmtime.dll"),
    "linux-x64": ("ELF", 62, "libwasmtime.so"),
    "linux-arm64": ("ELF", 183, "libwasmtime.so"),
    "osx-arm64": ("Mach-O", 0x0100000C, "libwasmtime.dylib"),
    "osx-x64": ("Mach-O", 0x01000007, "libwasmtime.dylib"),
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha256(stream):
    digest = hashlib.sha256()
    with stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def verify_binary(archive, path, binary_format, machine, native_library):
    with archive.open(path) as stream:
        header = stream.read(64)
        if binary_format == "PE":
            require(header[:2] == b"MZ", f"{path} is missing its DOS header")
            stream.seek(struct.unpack_from("<I", header, 60)[0])
            pe = stream.read(26)
            require(pe[:4] == b"PE\0\0", f"{path} is missing its PE header")
            actual_machine = struct.unpack_from("<H", pe, 4)[0]
            require(struct.unpack_from("<H", pe, 24)[0] == 0x20B, f"{path} is not PE32+")
            dll_flag = struct.unpack_from("<H", pe, 22)[0] & 0x2000
            require(bool(dll_flag) == native_library, f"{path} has an unexpected PE type")
        elif binary_format == "ELF":
            require(header[:6] == b"\x7fELF\x02\x01", f"{path} is not 64-bit little-endian ELF")
            file_type, actual_machine = struct.unpack_from("<HH", header, 16)
            require(file_type in ((3,) if native_library else (2, 3)), f"{path} has an unexpected ELF type")
        else:
            require(header[:4] == b"\xcf\xfa\xed\xfe", f"{path} is not 64-bit little-endian Mach-O")
            actual_machine, _, file_type = struct.unpack_from("<III", header, 4)
            require(file_type == (6 if native_library else 2), f"{path} has an unexpected Mach-O type")
            if machine == 0x0100000C:
                # Apple Silicon requires a code signature, including for local ad hoc builds.
                stream.seek(32)
                for _ in range(struct.unpack_from("<I", header, 16)[0]):
                    start = stream.tell()
                    command, size = struct.unpack("<II", stream.read(8))
                    if command == 0x1D:
                        break
                    stream.seek(start + size)
                else:
                    raise ValueError(f"{path} is missing its Mach-O code signature command")
    require(actual_machine == machine, f"{path} has machine {actual_machine:#x}, expected {machine:#x}")


def verify_package(package, wasmtime):
    with ZipFile(package) as archive, ZipFile(wasmtime) as upstream:
        metadata = ET.fromstring(archive.read("LeanSteady.Aspire.nuspec"))
        require(metadata.findtext("{*}metadata/{*}id") == "LeanSteady.Aspire", "Unexpected package ID")
        version = metadata.findtext("{*}metadata/{*}version")
        require(version, "LeanSteady.Aspire.nuspec has no package version")
        dependencies = metadata.findall("{*}metadata/{*}dependencies/{*}group/{*}dependency")
        require({item.get("id") for item in dependencies} == {"Aspire.Hosting", "Npgsql", "YamlDotNet"},
                "Unexpected package dependencies")
        upstream_metadata = ET.fromstring(upstream.read("Wasmtime.nuspec"))
        require(upstream_metadata.findtext("{*}metadata/{*}version") == WASMTIME_VERSION,
                f"Expected upstream Wasmtime {WASMTIME_VERSION}")
        entries = archive.namelist()
        essential = {"buildTransitive/LeanSteady.Aspire.targets", "lib/net10.0/LeanSteady.Aspire.dll",
                     "README.md", "README.ko.md"}
        missing = essential.difference(entries)
        require(not missing, f"Missing package files: {sorted(missing)}")

        managed_hash = sha256(upstream.open(WASMTIME_MANAGED))
        tool_entries = {name for name in entries if name.startswith("tools/") and not name.endswith("/")}
        require(len(entries) == len(set(entries)), "Package contains duplicate entries")
        expected_tools = set()
        results = {}
        for rid, (binary_format, machine, native) in PLATFORMS.items():
            prefix = f"tools/{rid}/"
            apphost = RUNNER + (".exe" if rid.startswith("win-") else "")
            names = {apphost, native, "LeanSteady.Sdk.dll", "Wasmtime.Dotnet.dll", f"{RUNNER}.dll",
                     f"{RUNNER}.deps.json", f"{RUNNER}.runtimeconfig.json"}
            paths = {prefix + name for name in names}
            expected_tools.update(paths)
            require(paths.issubset(tool_entries), f"Missing files for {rid}: {sorted(paths.difference(tool_entries))}")
            verify_binary(archive, prefix + apphost, binary_format, machine, native_library=False)
            verify_binary(archive, prefix + native, binary_format, machine, native_library=True)
            native_path = f"runtimes/{rid}/native/{native}"
            hashes = {name: sha256(archive.open(prefix + name)) for name in sorted(names)}
            require(hashes[native] == sha256(upstream.open(native_path)), f"Wasmtime native SHA-256 differs for {rid}")
            require(hashes["Wasmtime.Dotnet.dll"] == managed_hash, f"Wasmtime managed SHA-256 differs for {rid}")
            deps = json.loads(archive.read(prefix + f"{RUNNER}.deps.json"))
            target_name = deps["runtimeTarget"]["name"]
            require(target_name == f".NETCoreApp,Version=v10.0/{rid}", f"Unexpected runtime target for {rid}")
            assets = deps["targets"][target_name][f"Wasmtime/{WASMTIME_VERSION}"]
            require(set(assets["native"]) == {native_path} and set(assets["runtime"]) == {WASMTIME_MANAGED},
                    f"Unexpected Wasmtime dependency paths for {rid}")
            runtime = json.loads(archive.read(prefix + f"{RUNNER}.runtimeconfig.json"))["runtimeOptions"]
            require(runtime["tfm"] == "net10.0" and runtime["framework"]["name"] == "Microsoft.NETCore.App",
                    f"Runner for {rid} is not framework-dependent on .NET 10")
            results[rid] = {"format": binary_format, "machine": f"{machine:#x}", "sha256": hashes}
        require(tool_entries == expected_tools, f"Unexpected package files: {sorted(tool_entries - expected_tools)}")

    return {
        "verification": "package inspection",
        "package": {"name": package.name, "version": version, "sha256": sha256(package.open("rb"))},
        "upstreamWasmtime": {"version": WASMTIME_VERSION, "sha256": sha256(wasmtime.open("rb"))},
        "platforms": results,
    }


def main():
    parser = argparse.ArgumentParser(description="Inspect a LeanSteady Aspire package and compare its Wasmtime payloads.")
    parser.add_argument("package", type=Path, help="LeanSteady.Aspire .nupkg")
    parser.add_argument("wasmtime", type=Path, help=f"Upstream Wasmtime {WASMTIME_VERSION} .nupkg from the NuGet cache")
    args = parser.parse_args()
    try:
        print(json.dumps(verify_package(args.package, args.wasmtime), indent=2))
    except (OSError, ValueError, KeyError, BadZipFile, ET.ParseError, struct.error) as error:
        parser.exit(1, f"Package inspection failed: {error}\n")


if __name__ == "__main__":
    main()
