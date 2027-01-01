"""Stage or recheck the LeanSteady.Aspire NuGet candidate without publishing."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import tempfile
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import Request, urlopen
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile

from verify_aspire_package import PLATFORMS, WASMTIME_VERSION, require, sha256, verify_package


ROOT = Path(__file__).resolve().parents[2]
SDK_VERSION = "10.0.405"
APPHOST_VERSION = "10.0.16"
APPHOST_COMMIT = "70751fcf866e05a69b085a8d9e233b5da81aef80"
APPHOST_HASHES = {
    "win-x64": "d62e00bbc67dcf36519f938fc36cda246da8db8c06ac9df98f31bac9b3206555",
    "linux-x64": "bd1b92d7bd13e9707eee02c8f28ab3be8ca106f58cafa6527f9f8f69c6a1b9f1",
    "linux-arm64": "20d05a17590a16599edb39b2db14b3b2eff2c382d032db0b242ff0346fa7b64b",
    "osx-x64": "548ce7f99d1cd0e085f790d47daedd87f05725b575882681d924410b56b9768f",
    "osx-arm64": "bad3891a677ec252e26ccfbc4813b843516b0d825e6848d6d7763d1371ac5203",
}
WASMTIME_HASH = "661228005770c4a0e1435e1a606a52557f3fd1fda3993927559b40a900867208"
PACKAGE_ID = "LeanSteady.Aspire"
VERSION = "0.1.0-alpha.4"
PREVIOUS_VERSION = "0.1.0-alpha.3"
NORMALIZED_NUGET_VERSION = re.compile(
    r"[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?(?:-[a-z0-9-]+(?:\.[a-z0-9-]+)*)?", re.ASCII | re.IGNORECASE,
)
PACKAGE = f"{PACKAGE_ID}.{VERSION}.nupkg"
PROJECT = ROOT / f"src/{PACKAGE_ID}/{PACKAGE_ID}.csproj"
REPOSITORY = "https://github.com/rkttu/LeanSteady"
# Guest binaries and their corresponding sources have a separate release cycle.
TAG = "v0.1.0-alpha.3-aspire-assets"
RELEASE_API = f"https://api.github.com/repos/rkttu/LeanSteady/releases/tags/{TAG}"
NUGET_INDEX = "https://api.nuget.org/v3/index.json"
DEPENDENCIES = {"Aspire.Hosting": "13.6.5", "Npgsql": "10.0.3", "YamlDotNet": "18.1.2"}
LICENSE_EXPRESSION = "AGPL-3.0-only AND LGPL-3.0-only AND MIT AND (Apache-2.0 WITH LLVM-exception)"
ASSET_PINS = "src/LeanSteady.Aspire.Runner/prepared-assets.json"
PACKAGED_SOURCE = {
    "README.md": "docs/aspire.md",
    "README.ko.md": "docs/aspire.ko.md",
    "buildTransitive/LeanSteady.Aspire.targets": "src/LeanSteady.Aspire/buildTransitive/LeanSteady.Aspire.targets",
    "prepared-assets.json": ASSET_PINS,
    "licenses/LICENSE-MIT": "src/LeanSteady.Sdk/Network/upstream/LICENSE-MIT",
    **{f"licenses/{name}": f"LICENSES/{name}" for name in (
        "AGPL-3.0-only.txt", "GPL-3.0-only.txt", "LGPL-3.0-only.txt", "MIT.txt", "Wasmtime.txt",
        "DotNet-AppHost-MIT.txt", "DotNet-AppHost-Notices.txt",
    )},
}
GUEST_SOURCE_ASSETS = {
    "leansteady-aspire-alpha.3-SOURCES.md": "368874db721f2341cb8d0591933c1fd647d848d9008d0f8f37b57a3679bd61d1",
    "leansteady-aspire-alpha.3-guest-sources.tar.gz": "bfd1c4ca21447cf758c942b337c6314d22a49f2623be0f4e91548650021c560f",
    "leansteady-aspire-alpha.3-kernel-sources.tar.gz": "0f2419b55ffe55ddef7f7284ef66d294fa7ca894eafe3d3a074398110fba0c91",
    "leansteady-aspire-alpha.3-preparation-source.zip": "98581b1697c0f1d8daa8498bc89572599ecc280c471d89546c8f30f221bb37e9",
}
SECRET_MARKERS = re.compile(
    rb"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----"
    rb"|\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{50,}|oy2[a-z0-9]{43}\b)"
    rb"|\b(?:AKIA|ASIA)[A-Z0-9]{16}\b"
    rb"|(?i:https?://[^\s'\"<>:@/]+:[^\s'\"<>@/]+@)"
)


def request(url, *, metadata_token=None):
    query = Request(url, headers={
        "User-Agent": "LeanSteady-Aspire-NuGet-preflight",
        "Cache-Control": "no-cache",
    })
    if metadata_token:
        require(url == RELEASE_API, "The GitHub token is only for release metadata")
        query.add_unredirected_header("Authorization", f"Bearer {metadata_token}")
    return urlopen(query, timeout=90)


def read_json(url):
    with request(url) as response:
        return json.load(response)


def nuget_base():
    addresses = {
        entry["@id"].rstrip("/") for entry in read_json(NUGET_INDEX)["resources"]
        if entry.get("@type") == "PackageBaseAddress/3.0.0"
    }
    require(len(addresses) == 1, "Expected one package content resource in the NuGet.org service index")
    address, = addresses
    uri = urlsplit(address)
    require(uri.scheme == "https" and uri.netloc == "api.nuget.org" and not (uri.query or uri.fragment),
            "Unexpected NuGet.org package content resource")
    return address


def check_nuget_availability(base, *, require_available=False):
    # The NuGet.org content resource includes unlisted versions.
    url = f"{base}/{PACKAGE_ID.lower()}/index.json"
    try:
        response = read_json(url)
    except HTTPError as error:
        with error:
            if error.code != 404:
                raise
            body = ET.fromstring(error.read())
            require(body.tag == "Error" and body.findtext("Code") == "BlobNotFound",
                    "NuGet.org returned an unrecognized package lookup response")
        require(not require_available, f"NuGet.org did not return the registered {PACKAGE_ID} package")
        return {"url": url, "httpStatus": 404, "packageIdExists": False, "versionExists": False}

    versions = response.get("versions") if isinstance(response, dict) else None
    require(isinstance(versions, list) and versions and all(isinstance(version, str) and
            NORMALIZED_NUGET_VERSION.fullmatch(version) for version in versions),
            "NuGet.org returned an invalid version list")
    published = {version.lower() for version in versions}
    version_exists = VERSION.lower() in published
    if require_available:
        require(not version_exists, f"NuGet.org already contains {PACKAGE_ID} {VERSION}")
        require(PREVIOUS_VERSION.lower() in published, f"NuGet.org is missing {PACKAGE_ID} {PREVIOUS_VERSION}")
    return {"url": url, "httpStatus": 200, "packageIdExists": True, "versionExists": version_exists}


def verify_public_assets(metadata_token=None):
    try:
        with request(RELEASE_API, metadata_token=metadata_token) as response:
            release = json.load(response)
    except HTTPError as error:
        raise RuntimeError(f"GitHub release metadata request failed with HTTP {error.code}") from None
    require(release["tag_name"] == TAG and release["draft"] is False and release["prerelease"] is True,
            "Expected the public alpha.3 guest-asset prerelease")
    assets = {asset["name"]: asset for asset in release["assets"]}
    pins = json.loads((ROOT / ASSET_PINS).read_bytes())
    require(sorted(pin["id"] for pin in pins) == ["kernel", "postgres", "redis"], "Unexpected guest asset IDs")
    archives = {f"leansteady-aspire-alpha.3-{pin['id']}.zip": pin for pin in pins}
    expected = {**GUEST_SOURCE_ASSETS, **{name: pin["sha256"] for name, pin in archives.items()}}
    checksum = assets["SHA256SUMS"]
    download_root = f"{REPOSITORY}/releases/download/{TAG}"
    require(checksum["browser_download_url"] == f"{download_root}/SHA256SUMS", "Unexpected guest checksum URL")
    with request(checksum["browser_download_url"]) as response:
        sums = response.read(4097)
    require(len(sums) == checksum["size"] and len(sums) <= 4096 and
            sha256_bytes(sums) == checksum["digest"], "The public guest checksum manifest has changed")
    require(sums == "".join(f"{digest}  {name}\n" for name, digest in sorted(expected.items())).encode(),
            "The public guest checksum manifest differs from the runtime and corresponding-source pins")

    result = {}
    for name, digest in sorted(expected.items()):
        entry = assets[name]
        require(entry["browser_download_url"] == f"{download_root}/{name}" and entry["state"] == "uploaded"
                and entry["digest"] == f"sha256:{digest}" and entry["size"] > 0,
                f"Public release metadata differs for {name}")
        if name in archives:
            require(entry["size"] == archives[name]["length"], f"Public release size differs for {name}")
        result[name] = {"url": entry["browser_download_url"], "length": entry["size"], "sha256": digest}
    return {"url": release["html_url"], "assets": result}


def sha256_bytes(content):
    import hashlib

    return f"sha256:{hashlib.sha256(content).hexdigest()}"


def read_upstream(base, package_id, version, digest, cache):
    basename = f"{package_id}.{version}.nupkg"
    target = cache / package_id / version / basename
    mismatch = f"Official NuGet archive SHA-256 differs for {package_id}"
    if target.is_file():
        require(sha256(target.open("rb")) == digest, mismatch)
        return target

    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=".download-", dir=target.parent) as directory:
        download = Path(directory) / basename
        with request(f"{base}/{package_id}/{version}/{basename}") as response, download.open("xb") as stream:
            shutil.copyfileobj(response, stream)
        require(sha256(download.open("rb")) == digest, mismatch)
        download.replace(target)
    return target


def verify_apphost_notices(base, cache):
    for rid, digest in APPHOST_HASHES.items():
        package_id = f"microsoft.netcore.app.host.{rid}"
        upstream = read_upstream(base, package_id, APPHOST_VERSION, digest, cache)
        with ZipFile(upstream) as archive:
            manifest_name, = (entry for entry in archive.namelist() if entry.endswith(".nuspec"))
            repo = ET.fromstring(archive.read(manifest_name)).find("{*}metadata/{*}repository")
            require(repo is not None and repo.get("commit") == APPHOST_COMMIT, f"AppHost source differs for {rid}")
            for upstream_name, local_name in [("LICENSE.TXT", "DotNet-AppHost-MIT.txt"),
                                               ("THIRD-PARTY-NOTICES.TXT", "DotNet-AppHost-Notices.txt")]:
                # The checkout and the upstream ZIP can use different line endings.
                require(archive.read(upstream_name).replace(b"\r\n", b"\n") ==
                        (ROOT / "LICENSES" / local_name).read_bytes().replace(b"\r\n", b"\n"),
                        f"AppHost notice {upstream_name} differs for {rid}")
    return {"version": APPHOST_VERSION, "sourceCommit": APPHOST_COMMIT, "packageSha256": APPHOST_HASHES}


def verify_metadata_and_content(package, commit, platforms):
    expected_root = {
        "[Content_Types].xml", "_rels/.rels", f"{PACKAGE_ID}.nuspec",
        "package/services/metadata/core-properties/nuget.psmdcp",
        f"lib/net10.0/{PACKAGE_ID}.dll", f"lib/net10.0/{PACKAGE_ID}.xml", *PACKAGED_SOURCE,
    }
    expected_tools = {f"tools/{rid}/{name}" for rid, record in platforms.items() for name in record["sha256"]}
    with ZipFile(package) as archive:
        entries = set(archive.namelist())
        require(entries == expected_root | expected_tools, "The package contains an unexpected file or omits a required file")
        metadata = ET.fromstring(archive.read(f"{PACKAGE_ID}.nuspec")).find("{*}metadata")
        values = {"id": PACKAGE_ID, "version": VERSION, "title": "LeanSteady Aspire integration", "authors": "LeanSteady",
                  "readme": "README.md", "projectUrl": REPOSITORY, "tags": "aspire redis postgresql wasm leansteady"}
        require(all(metadata.findtext(f"{{*}}{name}") == value for name, value in values.items()) and
                bool((metadata.findtext("{*}description") or "").strip()), "Unexpected NuGet package metadata")
        repo = metadata.find("{*}repository")
        require(repo is not None and repo.get("url") == REPOSITORY and repo.get("type") == "git" and
                repo.get("commit") == commit, "The NuGet repository metadata does not identify the exact checkout")
        license_node = metadata.find("{*}license")
        require(license_node is not None and license_node.get("type") == "expression" and
                license_node.text == LICENSE_EXPRESSION, "Unexpected NuGet license expression")
        groups = list(metadata.find("{*}dependencies"))
        require(len(groups) == 1 and groups[0].get("targetFramework") == "net10.0", "Unexpected dependency groups")
        dependencies = {item.get("id"): item.get("version") for item in groups[0]}
        require(dependencies == DEPENDENCIES and len(groups[0]) == len(DEPENDENCIES), "Unexpected dependency versions")
        for name, source in PACKAGED_SOURCE.items():
            require(archive.read(name) == (ROOT / source).read_bytes(), f"Package entry {name} differs from the checkout")
        for name in sorted(entries):
            if name.startswith("tools/") and Path(name).name in {"Wasmtime.Dotnet.dll", "wasmtime.dll", "libwasmtime.so", "libwasmtime.dylib"}:
                # Upstream binary entries were verified byte for byte by verify_package.
                continue
            content = archive.read(name)
            candidates = [content]
            for offset in (0, 1):
                candidates.append(content[offset:].decode("utf-16le", errors="ignore").encode("utf-8", errors="ignore"))
            require(not any(SECRET_MARKERS.search(candidate) for candidate in candidates),
                    f"The package entry {name} contains a credential marker")
    return {"repositoryCommit": commit, "license": LICENSE_EXPRESSION, "dependencyVersions": dependencies,
            "readmesAndNotices": "match exact checkout", "allowedFiles": len(entries), "credentialMarkers": "none found"}


def inspect_package(package, commit, base, cache):
    require(package.name == PACKAGE, f"Expected the exact package name {PACKAGE}")
    upstream = read_upstream(base, "wasmtime", WASMTIME_VERSION, WASMTIME_HASH, cache)
    report = verify_package(package, upstream)
    report["metadata"] = verify_metadata_and_content(package, commit, report["platforms"])
    return report


def stage(output, commit, base, cache, metadata_token, *, require_available):
    output.mkdir(parents=True, exist_ok=True)
    require(not any(output.iterdir()), "Use an empty staging output directory")
    sdk = subprocess.check_output(["dotnet", "--version"], cwd=ROOT, text=True).strip()
    require(sdk == SDK_VERSION, f"Select .NET SDK {SDK_VERSION} for the verified .NET AppHost inputs")
    availability = check_nuget_availability(base, require_available=require_available)
    print(f"NuGet.org HTTP {availability['httpStatus']} for {PACKAGE_ID}. "
          f"ID exists = {availability['packageIdExists']}. Version exists = {availability['versionExists']}.")
    assets = verify_public_assets(metadata_token)

    config = cache.parent / "NuGet.Config"
    config.write_text(f'<configuration><packageSources><clear /><add key="nuget.org" value="{NUGET_INDEX}" />'
                      '</packageSources></configuration>\n', encoding="utf-8")
    env = {**os.environ, "DOTNET_CLI_HOME": str(cache.parent), "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1",
           "NUGET_PACKAGES": str(cache), "NUGET_HTTP_CACHE_PATH": str(cache.parent / "http-cache")}
    subprocess.run(["dotnet", "restore", str(PROJECT), "--configfile", str(config), "--locked-mode", "--no-http-cache",
                    "-p:Configuration=Release"], env=env, cwd=ROOT, check=True)
    scratch = cache.parent / "pack"
    subprocess.run(["dotnet", "pack", str(PROJECT), "--configuration", "Release", "--no-restore", "--output", str(scratch),
                    f"-p:RepositoryCommit={commit}", "-p:ContinuousIntegrationBuild=true"], env=env, cwd=ROOT, check=True)
    require([path.name for path in scratch.iterdir()] == [PACKAGE], "Release pack produced unexpected files")
    report = inspect_package(scratch / PACKAGE, commit, base, cache)
    report.update(dotnetSdk=sdk, nugetAvailability=availability, publicRelease=assets,
                  apphostUpstream=verify_apphost_notices(base, cache))
    shutil.copyfile(scratch / PACKAGE, output / PACKAGE)
    digest = report["package"]["sha256"]
    require(sha256((output / PACKAGE).open("rb")) == digest, "Staged package changed during copy")
    (output / "SHA256SUMS").write_bytes(f"{digest}  {PACKAGE}\n".encode())
    (output / "preflight.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"Staged {PACKAGE} (SHA-256 {digest})")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--output", type=Path, help="Empty output directory for the Release package and evidence")
    mode.add_argument("--check-package", type=Path, help="Previously verified candidate to recheck before publishing")
    parser.add_argument("--sha256", help="Required expected digest when rechecking an existing candidate")
    parser.add_argument("--require-available", action="store_true", help="Require the prior release and an unused candidate version")
    args = parser.parse_args()
    if args.check_package and (not args.sha256 or not re.fullmatch(r"[a-fA-F0-9]{64}", args.sha256)):
        parser.error("--check-package requires a 64-character --sha256 digest")
    if args.output and args.sha256:
        parser.error("--sha256 is only for --check-package")
    if args.check_package and args.require_available:
        parser.error("--require-available is only for --output; --check-package always checks version availability")

    metadata_token = os.environ.pop("LEANSTEADY_RELEASE_METADATA_TOKEN", None)
    try:
        commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        require(re.fullmatch(r"[a-f0-9]{40}", commit), "Could not identify the source commit")
        if args.check_package:
            require(sha256(args.check_package.open("rb")) == args.sha256.lower(), "Candidate SHA-256 differs from the verified digest")
        base = nuget_base()
        with tempfile.TemporaryDirectory(prefix="leansteady-aspire-stage-") as directory:
            cache = Path(directory) / "packages"
            if args.output:
                stage(args.output.resolve(), commit, base, cache, metadata_token, require_available=args.require_available)
            else:
                report = inspect_package(args.check_package, commit, base, cache)
                require(report["package"]["sha256"] == args.sha256.lower(), "Candidate changed during pre-publish verification")
                check_nuget_availability(base, require_available=True)
                print(f"Rechecked {PACKAGE} (SHA-256 {report['package']['sha256']}); NuGet.org candidate version is available")
    except (OSError, RuntimeError, ValueError, AttributeError, KeyError, BadZipFile, ET.ParseError, struct.error,
            subprocess.SubprocessError) as error:
        parser.exit(1, f"NuGet preflight failed: {error}\n")


if __name__ == "__main__":
    main()
