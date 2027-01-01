"""Fetch and verify the three Docker Hub official Linux/ARM64 images."""

import argparse
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener


IMAGES = ("redis", "nginx", "postgres")
REGISTRY = "https://registry-1.docker.io"
INDEX_TYPES = {
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
}
MANIFEST_TYPES = {
    "application/vnd.oci.image.manifest.v1+json",
    "application/vnd.docker.distribution.manifest.v2+json",
}
CONFIG_TYPES = {
    "application/vnd.oci.image.config.v1+json",
    "application/vnd.docker.container.image.v1+json",
}
LAYER_TYPES = {
    "application/vnd.oci.image.layer.v1.tar",
    "application/vnd.oci.image.layer.v1.tar+gzip",
    "application/vnd.docker.image.rootfs.diff.tar.gzip",
}
ACCEPT = ", ".join(sorted(INDEX_TYPES | MANIFEST_TYPES))
DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
JSON_LIMIT = 8 * 1024 * 1024
LAYER_LIMIT = 1024 * 1024 * 1024
CHUNK_SIZE = 1024 * 1024


def reference(image):
    return f"docker.io/library/{image}:alpine"


def json_object(raw, name):
    try:
        value = json.loads(raw)
    except (UnicodeError, ValueError) as error:
        raise ValueError(f"Invalid JSON in {name}") from error
    if not isinstance(value, dict):
        raise ValueError(f"Expected a JSON object in {name}")
    return value


def valid_digest(value):
    return isinstance(value, str) and DIGEST.fullmatch(value) is not None


@dataclass(frozen=True)
class Descriptor:
    digest: str
    size: int
    media_type: str

    @classmethod
    def parse(cls, value, media_types, limit, name):
        if not isinstance(value, dict):
            raise ValueError(f"Invalid descriptor for {name}")
        digest = value.get("digest")
        size = value.get("size")
        media_type = value.get("mediaType")
        if (
            not valid_digest(digest)
            or type(size) is not int
            or not 0 < size <= limit
            or not isinstance(media_type, str)
            or media_type not in media_types
        ):
            raise ValueError(f"Invalid digest, size, or media type for {name}")
        return cls(digest, size, media_type)

    def to_json(self):
        return {"digest": self.digest, "size": self.size, "mediaType": self.media_type}


def check_manifest(raw, media_type, name):
    obj = json_object(raw, name)
    if obj.get("schemaVersion") != 2 or obj.get("mediaType", media_type) != media_type:
        raise ValueError(f"Unsupported manifest format for {name}")
    return obj


def select_arm64(index):
    manifests = index.get("manifests")
    if not isinstance(manifests, list):
        raise ValueError("Image index has no manifest list")
    matches = []
    for manifest in manifests:
        platform = manifest.get("platform") if isinstance(manifest, dict) else None
        if (
            isinstance(platform, dict)
            and platform.get("os") == "linux"
            and platform.get("architecture") == "arm64"
            and platform.get("variant") in (None, "v8")
        ):
            matches.append(manifest)
    if len(matches) != 1:
        raise ValueError(f"Expected one Linux ARM64/v8 image, found {len(matches)}")
    return Descriptor.parse(matches[0], MANIFEST_TYPES, JSON_LIMIT, "ARM64 manifest")


def validate_config(config, layer_count):
    if (
        config.get("os") != "linux"
        or config.get("architecture") != "arm64"
        or config.get("variant") not in (None, "v8")
    ):
        raise ValueError("Image config does not identify Linux ARM64/v8")
    rootfs = config.get("rootfs")
    if not isinstance(rootfs, dict) or rootfs.get("type") != "layers":
        raise ValueError("Image config has no layered rootfs")
    diff_ids = rootfs.get("diff_ids")
    if (
        not isinstance(diff_ids, list)
        or len(diff_ids) != layer_count
        or not all(valid_digest(value) for value in diff_ids)
    ):
        raise ValueError("Image config diff IDs do not match the layer list")
    return diff_ids


@contextmanager
def atomic_file(path, descriptor=None):
    fd, filename = tempfile.mkstemp(prefix=f".{path.name}.", suffix=".part", dir=path.parent)
    temporary = Path(filename)
    try:
        with os.fdopen(fd, "wb") as stream:
            yield stream
        try:
            temporary.replace(path)
        except PermissionError:
            # A parallel pull may already be verifying the same entry on Windows.
            if descriptor is None or not matches_file(path, descriptor):
                raise
    finally:
        temporary.unlink(missing_ok=True)


def matches_file(path, descriptor):
    if path.is_symlink():
        return False
    try:
        with path.open("rb") as stream:
            if os.fstat(stream.fileno()).st_size != descriptor.size:
                return False
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
            return f"sha256:{digest}" == descriptor.digest
    except FileNotFoundError:
        return False


class HttpsRedirectHandler(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if urlsplit(newurl).scheme != "https":
            raise ValueError("Docker Hub redirected to a non-HTTPS URL")
        redirected = super().redirect_request(req, fp, code, msg, headers, newurl)
        if redirected is not None:
            redirected.remove_header("Authorization")
        return redirected


class ImagePull:
    def __init__(self, image, cache, offline):
        self.image = image
        self.cache = cache
        self.offline = offline
        self.opener = build_opener(HttpsRedirectHandler)
        self.token = None
        self.cache_hits = 0
        self.downloads = 0
        self.download_bytes = 0

    def _request_token(self):
        scope = quote(f"repository:library/{self.image}:pull", safe="")
        auth_url = f"https://auth.docker.io/token?service=registry.docker.io&scope={scope}"
        with self.opener.open(auth_url, timeout=45) as response:
            token = json_object(response.read(JSON_LIMIT + 1), "Docker Hub token").get("token")
        if not isinstance(token, str) or not token:
            raise ValueError("Docker Hub did not return a pull token")
        return token

    def _open_registry(self, url):
        request = Request(url, headers={"Accept": ACCEPT})
        request.add_unredirected_header("Authorization", f"Bearer {self.token}")
        return self.opener.open(request, timeout=45)

    def request(self, endpoint):
        if self.offline:
            raise ValueError("Network access is disabled")
        try:
            if self.token is None:
                self.token = self._request_token()
            url = f"{REGISTRY}/v2/library/{self.image}/{endpoint}"
            try:
                return self._open_registry(url)
            except HTTPError as error:
                if error.code != 401 or error.url != url:
                    raise
                error.close()
            self.token = self._request_token()
            return self._open_registry(url)
        except HTTPError as error:
            error.close()
            raise ValueError(f"Docker Hub HTTP {error.code} for {self.image} {endpoint}") from error
        except URLError as error:
            raise ValueError(f"Docker Hub connection failed for {self.image} {endpoint}") from error

    def path_for(self, descriptor):
        return self.cache / descriptor.digest.removeprefix("sha256:")

    def record_download(self, size):
        self.downloads += 1
        self.download_bytes += size

    def resolve_index(self):
        with self.request("manifests/alpine") as response:
            raw = response.read(JSON_LIMIT + 1)
            descriptor = Descriptor.parse(
                {
                    "digest": response.headers.get("Docker-Content-Digest"),
                    "size": len(raw),
                    "mediaType": response.headers.get_content_type(),
                },
                INDEX_TYPES,
                JSON_LIMIT,
                "alpine index",
            )
        if "sha256:" + hashlib.sha256(raw).hexdigest() != descriptor.digest:
            raise ValueError("Docker-Content-Digest does not match the alpine index")
        path = self.path_for(descriptor)
        if not matches_file(path, descriptor):
            with atomic_file(path, descriptor) as stream:
                stream.write(raw)
        self.record_download(descriptor.size)
        return descriptor, raw

    def fetch(self, category, descriptor):
        path = self.path_for(descriptor)
        if matches_file(path, descriptor):
            self.cache_hits += 1
            return path
        if self.offline:
            raise ValueError(f"Missing or corrupt cache entry for {self.image} {descriptor.digest}")
        with (
            self.request(f"{category}/{descriptor.digest}") as response,
            atomic_file(path, descriptor) as stream,
        ):
            remaining = descriptor.size
            digest = hashlib.sha256()
            while chunk := response.read(min(CHUNK_SIZE, remaining + 1)):
                remaining -= len(chunk)
                if remaining < 0:
                    raise ValueError(f"Size exceeds descriptor for {descriptor.digest}")
                digest.update(chunk)
                stream.write(chunk)
            if remaining or f"sha256:{digest.hexdigest()}" != descriptor.digest:
                raise ValueError(f"Size or SHA-256 mismatch for {descriptor.digest}")
        self.record_download(descriptor.size)
        return path

    def prepare(self, pin):
        started = time.perf_counter()
        if pin is None:
            index, index_bytes = self.resolve_index()
        else:
            if not isinstance(pin, dict) or pin.get("reference") != reference(self.image):
                raise ValueError(f"Missing or invalid pin for {reference(self.image)}")
            index = Descriptor.parse(pin.get("index"), INDEX_TYPES, JSON_LIMIT, "pinned index")
            index_bytes = self.fetch("manifests", index).read_bytes()
        index_obj = check_manifest(index_bytes, index.media_type, "image index")
        manifest = select_arm64(index_obj)
        if pin is not None:
            pinned = Descriptor.parse(pin.get("manifest"), MANIFEST_TYPES, JSON_LIMIT, "pinned manifest")
            if manifest != pinned:
                raise ValueError(f"ARM64 manifest does not match the pin for {self.image}")
        manifest_bytes = self.fetch("manifests", manifest).read_bytes()
        manifest_obj = check_manifest(manifest_bytes, manifest.media_type, "ARM64 manifest")
        config = Descriptor.parse(manifest_obj.get("config"), CONFIG_TYPES, JSON_LIMIT, "config")
        layer_list = manifest_obj.get("layers")
        if not isinstance(layer_list, list):
            raise ValueError("Image manifest has no layer list")
        layers = [
            Descriptor.parse(layer, LAYER_TYPES, LAYER_LIMIT, f"layer {number}")
            for number, layer in enumerate(layer_list, start=1)
        ]
        config_path = self.fetch("blobs", config)
        config_obj = json_object(config_path.read_bytes(), "ARM64 config")
        diff_ids = validate_config(config_obj, len(layers))
        layer_paths = [str(self.fetch("blobs", layer)) for layer in layers]
        new_pin = {
            "reference": reference(self.image),
            "index": index.to_json(),
            "manifest": manifest.to_json(),
        }
        return new_pin, {
            "reference": reference(self.image),
            "index_digest": index.digest,
            "manifest_digest": manifest.digest,
            "config_descriptor": config.to_json(),
            "layer_descriptors": [layer.to_json() for layer in layers],
            "config": config_obj,
            "layers": layer_paths,
            "diff_ids": diff_ids,
            "cache_hits": self.cache_hits,
            "downloads": self.downloads,
            "download_bytes": self.download_bytes,
            "prepare_seconds": round(time.perf_counter() - started, 3),
        }


def prepare_images(images, cache, lock, *, resolve=False, offline=False):
    """Return verified image config and ordered layer paths for each image."""
    requested = tuple(dict.fromkeys(images))
    if not requested or any(image not in IMAGES for image in requested):
        raise ValueError(f"Supported images: {', '.join(IMAGES)}")
    if resolve and (offline or set(requested) != set(IMAGES)):
        raise ValueError("Resolving tags requires all three images and network access")
    cache = Path(cache).resolve() / "sha256"
    cache.mkdir(parents=True, exist_ok=True)
    lock = Path(lock)
    pins = {}
    if not resolve:
        with lock.open("rb") as stream:
            raw = stream.read(JSON_LIMIT + 1)
        if len(raw) > JSON_LIMIT:
            raise ValueError("Pin file exceeds the size limit")
        lock_doc = json_object(raw, "pin file")
        pins = lock_doc.get("images")
        if lock_doc.get("schemaVersion") != 1 or not isinstance(pins, dict):
            raise ValueError("Unsupported pin file format")
    results = {}
    for image in requested:
        if not resolve and not isinstance(pins.get(image), dict):
            raise ValueError(f"Pin file has no valid entry for {reference(image)}")
        pin, results[image] = ImagePull(image, cache, offline).prepare(pins.get(image))
        if resolve:
            pins[image] = pin
    if resolve:
        lock.parent.mkdir(parents=True, exist_ok=True)
        with atomic_file(lock) as stream:
            doc = {"schemaVersion": 1, "images": pins}
            stream.write((json.dumps(doc, indent=2) + "\n").encode("utf-8"))
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image", choices=(*IMAGES, "all"))
    parser.add_argument("--cache", required=True, type=Path)
    parser.add_argument("--lock", default=Path(__file__).with_name("pins.json"), type=Path)
    parser.add_argument("--resolve", action="store_true", help="refresh all three alpine pins")
    parser.add_argument("--offline", action="store_true", help="use verified cache entries only")
    args = parser.parse_args()
    images = IMAGES if args.image == "all" else (args.image,)
    try:
        result = prepare_images(
            images, args.cache, args.lock, resolve=args.resolve, offline=args.offline
        )
    except (ValueError, OSError) as error:
        parser.exit(1, f"{error}\n")
    json.dump(result, sys.stdout, indent=2)
    print()


if __name__ == "__main__":
    main()
