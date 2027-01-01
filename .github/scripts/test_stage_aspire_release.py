import io
import unittest
from unittest.mock import patch
from urllib.error import HTTPError

import stage_aspire_release as release


class VersionChecks(unittest.TestCase):
    def check(self, versions, publish=True):
        with patch.object(release, "read_json", return_value={"versions": versions}):
            return release.check_nuget_availability("https://api.nuget.org/v3-flatcontainer",
                                                    require_available=publish)

    def test_new_version_of_existing_package(self):
        result = self.check([release.PREVIOUS_VERSION])
        self.assertTrue(result["packageIdExists"])
        self.assertFalse(result["versionExists"])

    def test_duplicate_is_allowed_only_for_dry_runs(self):
        versions = [release.PREVIOUS_VERSION, release.VERSION.upper()]
        self.assertTrue(self.check(versions, publish=False)["versionExists"])
        with self.assertRaisesRegex(ValueError, "already contains"):
            self.check(versions)

    def test_missing_previous_version_or_invalid_index(self):
        for versions in (["0.0.1"], [], [release.PREVIOUS_VERSION, "invalid"]):
            with self.subTest(versions=versions), self.assertRaises(ValueError):
                self.check(versions)

    def test_missing_package_cannot_be_published(self):
        body = io.BytesIO(b"<Error><Code>BlobNotFound</Code></Error>")
        error = HTTPError("https://api.nuget.org/", 404, "Not Found", {}, body)
        with patch.object(release, "read_json", side_effect=error), self.assertRaisesRegex(ValueError, "registered"):
            release.check_nuget_availability("https://api.nuget.org/v3-flatcontainer", require_available=True)


if __name__ == "__main__":
    unittest.main()
