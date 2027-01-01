import gzip
import hashlib
import io
import json
from email.message import Message
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import Request

import registry


OCI_INDEX = "application/vnd.oci.image.index.v1+json"
OCI_MANIFEST = "application/vnd.oci.image.manifest.v1+json"
OCI_CONFIG = "application/vnd.oci.image.config.v1+json"
OCI_LAYER = "application/vnd.oci.image.layer.v1.tar+gzip"


def digest(raw):
    return "sha256:" + hashlib.sha256(raw).hexdigest()


def descriptor(raw, media_type):
    return {"digest": digest(raw), "size": len(raw), "mediaType": media_type}


def json_bytes(value):
    return json.dumps(value, separators=(",", ":")).encode("utf-8")


class Response(io.BytesIO):
    def __init__(self, body, media_type="application/octet-stream", declared_digest=None):
        super().__init__(body)
        self.headers = Message()
        self.headers["Content-Type"] = media_type
        self.headers["Docker-Content-Digest"] = declared_digest or digest(body)


class RegistryTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.cache = self.directory / "cache"
        self.pin_file = self.directory / "pins.json"
        self.raw_layer = b"synthetic uncompressed layer data"
        self.layer = gzip.compress(self.raw_layer, mtime=0)
        self.create_image()

    def create_image(self, architecture="arm64"):
        layer = descriptor(self.layer, OCI_LAYER)
        self.config = json_bytes({
            "architecture": architecture,
            "os": "linux",
            "rootfs": {"type": "layers", "diff_ids": [digest(self.raw_layer)]},
            "config": {"Entrypoint": ["/entrypoint"], "Cmd": ["serve"]},
        })
        config = descriptor(self.config, OCI_CONFIG)
        self.manifest = json_bytes({
            "schemaVersion": 2,
            "mediaType": OCI_MANIFEST,
            "config": config,
            "layers": [layer],
        })
        manifest = descriptor(self.manifest, OCI_MANIFEST)
        self.index = json_bytes({
            "schemaVersion": 2,
            "mediaType": OCI_INDEX,
            "manifests": [
                {**manifest, "platform": {"os": "linux", "architecture": "amd64"}},
                {**manifest, "platform": {"os": "linux", "architecture": "arm64", "variant": "v8"}},
                {**manifest, "platform": {"os": "unknown", "architecture": "unknown"}},
            ],
        })
        index = descriptor(self.index, OCI_INDEX)
        self.responses = {
            "manifests/alpine": (self.index, OCI_INDEX),
            f"manifests/{index['digest']}": (self.index, OCI_INDEX),
            f"manifests/{manifest['digest']}": (self.manifest, OCI_MANIFEST),
            f"blobs/{config['digest']}": (self.config, OCI_CONFIG),
            f"blobs/{layer['digest']}": (self.layer, OCI_LAYER),
        }
        self.pin = {
            "reference": registry.reference("redis"),
            "index": index,
            "manifest": manifest,
        }
        self.write_pin(self.pin)

    def write_pin(self, pin):
        self.pin_file.write_bytes(json_bytes({"schemaVersion": 1, "images": {"redis": pin}}))

    def respond(self, endpoint):
        return Response(*self.responses[endpoint])

    def prepare_redis(self, *, offline=False):
        return registry.prepare_images(["redis"], self.cache, self.pin_file, offline=offline)["redis"]

    def test_cold_pull_is_by_digest_and_warm_cache_needs_no_network(self):
        with patch.object(registry.ImagePull, "request", side_effect=self.respond) as request:
            cold = self.prepare_redis()
            self.assertEqual(4, cold["downloads"])
            self.assertNotIn("manifests/alpine", [call.args[0] for call in request.call_args_list])
        self.assertEqual(digest(self.manifest), cold["manifest_digest"])
        self.assertEqual([digest(self.raw_layer)], cold["diff_ids"])
        self.assertEqual(self.layer, Path(cold["layers"][0]).read_bytes())
        with patch.object(registry.ImagePull, "request", side_effect=AssertionError("network used")):
            warm = self.prepare_redis(offline=True)
        self.assertEqual(0, warm["downloads"])
        self.assertEqual(4, warm["cache_hits"])

    def test_expired_token_retries_only_the_failed_blob(self):
        calls = []
        tokens = iter(("original", "refreshed"))
        failed = io.BytesIO()

        def respond(request, timeout):
            if isinstance(request, str):
                self.assertTrue(request.startswith("https://auth.docker.io/token?"))
                return Response(json_bytes({"token": next(tokens)}))
            endpoint = request.full_url.split("/library/redis/")[1]
            bearer = request.get_header("Authorization")
            calls.append((endpoint, bearer))
            if endpoint == f"blobs/{digest(self.config)}" and bearer == "Bearer original":
                raise HTTPError(request.full_url, 401, "expired", {}, failed)
            return self.respond(endpoint)

        with patch.object(registry, "build_opener") as opener:
            opener.return_value.open.side_effect = respond
            result = self.prepare_redis()
        self.assertTrue(failed.closed)
        self.assertEqual(4, result["downloads"])
        self.assertEqual(calls, [
            (f"manifests/{digest(self.index)}", "Bearer original"),
            (f"manifests/{digest(self.manifest)}", "Bearer original"),
            (f"blobs/{digest(self.config)}", "Bearer original"),
            (f"blobs/{digest(self.config)}", "Bearer refreshed"),
            (f"blobs/{digest(self.layer)}", "Bearer refreshed"),
        ])

    def test_token_refresh_is_bounded_and_only_for_registry_401(self):
        for site, status, expected in (("registry", 401, 4), ("registry", 403, 2),
                                       ("auth", 401, 1), ("redirect", 401, 2)):
            def reject(request, timeout):
                if isinstance(request, str):
                    if site != "auth":
                        return Response(json_bytes({"token": "expired"}))
                    url = request
                else:
                    url = "https://cdn.example/blob" if site == "redirect" else request.full_url
                raise HTTPError(url, status, "denied", {}, io.BytesIO())

            with self.subTest(site=site, status=status), patch.object(registry, "build_opener") as opener:
                opener.return_value.open.side_effect = reject
                with self.assertRaisesRegex(ValueError, f"HTTP {status}"):
                    self.prepare_redis()
                self.assertEqual(expected, opener.return_value.open.call_count)
                self.assertEqual([], list(self.cache.rglob("*.part")))

    def test_corrupt_cached_layer_fails_offline_and_repairs_online(self):
        with patch.object(registry.ImagePull, "request", side_effect=self.respond):
            result = self.prepare_redis()
        path = Path(result["layers"][0])
        path.write_bytes(bytes(len(self.layer)))
        with self.assertRaisesRegex(ValueError, "Missing or corrupt cache entry"):
            self.prepare_redis(offline=True)
        with patch.object(registry.ImagePull, "request", side_effect=self.respond) as request:
            result = self.prepare_redis()
            request.assert_called_once_with(f"blobs/{digest(self.layer)}")
        self.assertEqual(3, result["cache_hits"])
        self.assertEqual(self.layer, path.read_bytes())

    def test_invalid_downloads_never_publish_blob_or_leave_partial_file(self):
        endpoint = f"blobs/{digest(self.layer)}"
        expected = self.cache / "sha256" / digest(self.layer).split(":")[1]
        for invalid in (b"", self.layer + b"!", bytes(len(self.layer))):
            with self.subTest(length=len(invalid)):
                self.responses[endpoint] = (invalid, OCI_LAYER)
                with patch.object(registry.ImagePull, "request", side_effect=self.respond):
                    with self.assertRaisesRegex(ValueError, "Size"):
                        self.prepare_redis()
                self.assertFalse(expected.exists())
                self.assertEqual([], list(expected.parent.glob("*.part")))

    def test_requires_digest_header_when_resolving_mutable_tag(self):
        self.responses["manifests/alpine"] = (self.index, OCI_INDEX, digest(b"different content"))
        with patch.object(registry.ImagePull, "request", side_effect=self.respond):
            with self.assertRaisesRegex(ValueError, "Docker-Content-Digest"):
                registry.prepare_images(registry.IMAGES, self.cache, self.pin_file, resolve=True)
        self.assertEqual(self.pin, json.loads(self.pin_file.read_bytes())["images"]["redis"])

    def test_resolve_writes_all_pins(self):
        with patch.object(registry.ImagePull, "request", side_effect=self.respond):
            results = registry.prepare_images(registry.IMAGES, self.cache, self.pin_file, resolve=True)
        pins = json.loads(self.pin_file.read_bytes())["images"]
        self.assertEqual(set(registry.IMAGES), set(pins))
        for image in registry.IMAGES:
            self.assertEqual(registry.reference(image), pins[image]["reference"])
            self.assertEqual(results[image]["manifest_digest"], pins[image]["manifest"]["digest"])

    def test_does_not_fall_back_to_mutable_tag_if_pin_is_null_or_wrong(self):
        self.write_pin(None)
        with patch.object(registry.ImagePull, "request") as request:
            with self.assertRaisesRegex(ValueError, "no valid entry"):
                self.prepare_redis()
            request.assert_not_called()
        self.pin["manifest"]["digest"] = digest(b"different ARM64 manifest")
        self.write_pin(self.pin)
        with patch.object(registry.ImagePull, "request", side_effect=self.respond) as request:
            with self.assertRaisesRegex(ValueError, "does not match the pin"):
                self.prepare_redis()
            request.assert_called_once_with(f"manifests/{digest(self.index)}")

    def test_rejects_config_for_other_architecture_before_layers(self):
        self.create_image("amd64")
        with patch.object(registry.ImagePull, "request", side_effect=self.respond) as request:
            with self.assertRaisesRegex(ValueError, "config does not identify Linux ARM64"):
                self.prepare_redis()
            self.assertNotIn(f"blobs/{digest(self.layer)}", [call.args[0] for call in request.call_args_list])

    def test_rejects_missing_or_ambiguous_arm64_selection(self):
        manifests = json.loads(self.index)["manifests"]
        for candidates in ([manifests[0]], [manifests[1], manifests[1]]):
            with self.subTest(candidate_count=len(candidates)):
                with self.assertRaisesRegex(ValueError, "Expected one Linux ARM64/v8"):
                    registry.select_arm64({"manifests": candidates})

    def test_rejects_pathlike_digest(self):
        bad = dict(self.pin["manifest"], digest="sha256:../../file")
        with self.assertRaisesRegex(ValueError, "Invalid digest"):
            registry.Descriptor.parse(bad, registry.MANIFEST_TYPES, registry.JSON_LIMIT, "manifest")

    def test_redirect_requires_https_and_drops_authorization(self):
        request = Request(registry.REGISTRY, headers={"Authorization": "Bearer fake"})
        handler = registry.HttpsRedirectHandler()
        redirect = handler.redirect_request(request, None, 307, "", {}, "https://cdn.example/")
        self.assertFalse(redirect.has_header("Authorization"))
        with self.assertRaisesRegex(ValueError, "non-HTTPS"):
            handler.redirect_request(request, None, 307, "", {}, "http://cdn.example/")


if __name__ == "__main__":
    unittest.main()
