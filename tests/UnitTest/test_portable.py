import base64
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile

spec = importlib.util.spec_from_file_location("portable", Path(__file__).resolve().parents[2] / "tools/Release/portable.py")
sdk = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sdk)


class UnitTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.repo = "FullHouseDevelopment/FullHouse.Auth"
        self.version = "1.2.3"
        self.profile = sdk.profile(self.repo, self.version)

    def archive(self, filename, member, payload):
        with tarfile.open(self.root / filename, "w:gz") as archive:
            item = tarfile.TarInfo(member)
            item.size = len(payload)
            archive.addfile(item, io.BytesIO(payload))

    def test_wheel_and_sdist_must_agree_with_the_tag(self):
        name, (wheel, source) = self.profile["python"]
        data = f"Name: {name}\nVersion: 1.2.3\n".encode()
        with zipfile.ZipFile(self.root / wheel, "w") as archive:
            archive.writestr("fullhouse_auth-1.2.3.dist-info/METADATA", data)
        with self.assertRaises(ValueError):
            sdk.verify(self.root, self.repo, self.version)
        member = "fullhouse_auth-1.2.3/PKG-INFO"
        self.archive(source, member, data)
        sdk.verify(self.root, self.repo, self.version)
        self.archive(source, member, data.replace(b"1.2.3", b"2.0.0"))
        with self.assertRaises(ValueError):
            sdk.verify(self.root, self.repo, self.version)

    def test_npm_registry_override_is_rejected(self):
        name, (filename,) = self.profile["npm"]
        self.archive(filename, "package/package.json", json.dumps({
            "name": name, "version": self.version, "publishConfig": {"registry": "https://registry.npmjs.org"}
        }).encode())
        with self.assertRaises(ValueError):
            sdk.verify(self.root, self.repo, self.version)

    @patch.dict(os.environ, {"GH_TOKEN":"fixture"})
    def test_registry_retry_can_only_reuse_identical_integrity(self):
        _, (filename,) = self.profile["npm"]
        (self.root / filename).write_bytes(b"fixture")
        expected = "sha512-" + base64.b64encode(hashlib.sha512(b"fixture").digest()).decode()
        pushed = []
        def check(values, allow=True):
            remote = iter(values)
            sdk.publish_npm(self.root, self.repo, self.version, allow, read=lambda *_: next(remote),
                            run=lambda *a, **k: pushed.append(True))
        check([None, expected])
        check([expected])
        self.assertEqual(pushed, [True])
        with self.assertRaises(ValueError): check(["sha512-conflict"])
        with self.assertRaises(ValueError): check([None], False)
        self.assertEqual(pushed, [True])


if __name__ == "__main__":
    unittest.main()
