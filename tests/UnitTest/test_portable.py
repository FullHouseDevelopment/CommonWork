import base64
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import tarfile
import tempfile
import subprocess
import shutil
from urllib.error import HTTPError
import unittest
from unittest.mock import patch, Mock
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

    def git(self, *args):
        subprocess.run(["git", *args], cwd=self.root, check=True, stdout=subprocess.DEVNULL,
                       stderr=subprocess.DEVNULL)

    def commit(self):
        self.git("add", ".")
        self.git("commit", "-m", "fixture", "--allow-empty")

    def initialize_git(self):
        self.git("init", "-b", "main")
        self.git("config", "user.name", "Fixture")
        self.git("config", "user.email", "fixture@example.invalid")
        self.git("config", "commit.gpgsign", "false")

    def test_manifest_cannot_silently_omit_existing_sdk(self):
        self.initialize_git()
        (self.root / "sdk/python").mkdir(parents=True)
        (self.root / "sdk/python/pyproject.toml").write_text("[project]")
        self.commit()
        with patch.object(sdk.Path, "cwd", return_value=self.root):
            with self.assertRaisesRegex(ValueError, "manifest required"):
                sdk.stage(self.root, self.repo, self.version)
            manifest = self.root / ".github/release/sdk-packages.json"
            manifest.parent.mkdir(parents=True)
            manifest.write_text('{"npm":"@fullhousedevelopment/auth"}')
            self.commit()
            with self.assertRaisesRegex(ValueError, "Invalid or incomplete"):
                sdk.stage(self.root, self.repo, self.version)

    def test_legacy_repo_with_no_sdk_does_not_require_portable_profile(self):
        self.initialize_git()
        self.commit()
        with patch.object(sdk.Path, "cwd", return_value=self.root):
            sdk.stage(self.root, "FullHouseDevelopment/Future.Service", self.version)

    def test_exact_commit_staging_and_artifact_handoff(self):
        self.initialize_git()
        name, (wheel, source) = self.profile["python"]
        version_file = self.root / "sdk/python/fullhouse_auth/_version.py"
        version_file.parent.mkdir(parents=True)
        version_file.write_text('__version__ = "0.0.0"\n')
        project = self.root / "sdk/python/pyproject.toml"
        project.write_text("[project]")
        manifest = self.root / ".github/release/sdk-packages.json"
        manifest.parent.mkdir(parents=True)
        manifest.write_text(json.dumps({"python": name}))
        script = self.root / ".github/ci/check-python-sdk.sh"
        script.parent.mkdir(parents=True)
        script.write_text("""set -eu
python3 - <<'PY'
import os, io, pathlib, tarfile, zipfile
out = pathlib.Path(os.environ['SDK_ARTIFACT_DIR'])
assert pathlib.Path('sdk/python/fullhouse_auth/_version.py').read_text() == '__version__ = "1.2.3"\\n'
data = b'Name: fullhouse-auth\\nVersion: 1.2.3\\n'
with zipfile.ZipFile(out / 'fullhouse_auth-1.2.3-py3-none-any.whl', 'w') as archive:
    archive.writestr('fullhouse_auth-1.2.3.dist-info/METADATA', data)
with tarfile.open(out / 'fullhouse_auth-1.2.3.tar.gz', 'w:gz') as archive:
    entry = tarfile.TarInfo('fullhouse_auth-1.2.3/PKG-INFO')
    entry.size = len(data)
    archive.addfile(entry, io.BytesIO(data))
PY
""")
        self.commit()
        # Working-tree deletion must not conceal the SDK at the selected HEAD.
        project.unlink()
        manifest.unlink()
        out = self.root / "out"
        out.mkdir()
        with patch.object(sdk.Path, "cwd", return_value=self.root):
            sdk.stage(out, self.repo, self.version)
        self.assertEqual({x.name for x in out.iterdir()}, {wheel, source})
        self.assertEqual(version_file.read_text(), '__version__ = "0.0.0"\n')
        self.assertFalse(manifest.exists())
        sdk.verify(out, self.repo, self.version)
        # Committed incorrect build output must not become a release candidate.
        self.git("checkout", "--", str(project.relative_to(self.root)), str(manifest.relative_to(self.root)))
        for mutation in ('rm "$SDK_ARTIFACT_DIR/' + wheel + '"',
                         'touch "$SDK_ARTIFACT_DIR/unexpected"'):
            with self.subTest(mutation=mutation):
                self.git("checkout", "--", str(script.relative_to(self.root)))
                original = script.read_text().split("\n# mutation\n")[0]
                script.write_text(original + "\n# mutation\n" + mutation + "\n")
                self.commit()
                with tempfile.TemporaryDirectory() as output, patch.object(sdk.Path, "cwd", return_value=self.root):
                    with self.assertRaisesRegex(ValueError, "Wrong staged"):
                        sdk.stage(Path(output), self.repo, self.version)
                    self.assertEqual(list(Path(output).iterdir()), [])

    def npm_metadata(self):
        name, _ = self.profile["npm"]
        return {"name": name, "version": self.version,
                "publishConfig": {"registry": sdk.REGISTRY, "access": "restricted"},
                "repository": {"type": "git", "url": "git+https://github.com/" + self.repo + ".git",
                               "directory": "sdk/typescript"}}

    def test_private_npm_metadata_requires_matching_repository(self):
        name, (filename,) = self.profile["npm"]
        data = {"name": name, "version": self.version,
                "publishConfig": {"registry": sdk.REGISTRY, "access": "restricted"},
                "repository": {"type": "git", "url": "git+https://github.com/" + self.repo + ".git",
                               "directory": "sdk/typescript"}}
        self.archive(filename, "package/package.json", json.dumps(data).encode())
        sdk.verify(self.root, self.repo, self.version)
        data["repository"]["directory"] = "elsewhere"
        self.archive(filename, "package/package.json", json.dumps(data).encode())
        with self.assertRaises(ValueError):
            sdk.verify(self.root, self.repo, self.version)

    @unittest.skipUnless(shutil.which("npm"), "npm unavailable")
    def test_real_npm_pack_is_accepted_offline(self):
        package = self.root / "source"
        package.mkdir()
        (package / "package.json").write_text(json.dumps(self.npm_metadata()))
        (package / "index.js").write_text("export const value = 42;")
        subprocess.run(["npm", "pack", "--offline", "--ignore-scripts", "--pack-destination", str(self.root)],
                       cwd=package, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        _, (filename,) = self.profile["npm"]
        self.assertTrue((self.root / filename).is_file())
        sdk.verify(self.root, self.repo, self.version)

    def test_npm_metadata_mutations_are_isolated(self):
        _, (filename,) = self.profile["npm"]
        for field, value in (("registry", "https://registry.npmjs.org"), ("access", "public")):
            data = self.npm_metadata()
            data["publishConfig"][field] = value
            self.archive(filename, "package/package.json", json.dumps(data).encode())
            with self.assertRaises(ValueError):
                sdk.verify(self.root, self.repo, self.version)
        data = self.npm_metadata()
        data["repository"]["url"] = "git+https://github.com/other/repo.git"
        self.archive(filename, "package/package.json", json.dumps(data).encode())
        with self.assertRaises(ValueError):
            sdk.verify(self.root, self.repo, self.version)

    def test_npm_archive_aliases_and_manifest_collisions_fail(self):
        _, (filename,) = self.profile["npm"]
        valid = json.dumps(self.npm_metadata()).encode()
        for alias in ("package/./package.json", "package//package.json", "package/PACKAGE.JSON",
                      "package/package.json", r"package\package.json", "other/package.json",
                      "package/package.json/child", "package/package.json.", "package/../package.json"):
            with self.subTest(alias=alias):
                with tarfile.open(self.root / filename, "w:gz") as archive:
                    for member in ("package/package.json", alias):
                        entry = tarfile.TarInfo(member)
                        entry.size = len(valid)
                        archive.addfile(entry, io.BytesIO(valid))
                with self.assertRaises(ValueError):
                    sdk.verify(self.root, self.repo, self.version)
        self.archive(filename, "package/package.json", valid[:-1] + b', "name":"other"}')
        with self.assertRaises(ValueError):
            sdk.verify(self.root, self.repo, self.version)

    def test_registry_http_privacy_and_missing_version(self):
        name, _ = self.profile["npm"]
        integrity = "sha512-" + base64.b64encode(hashlib.sha512(b"fixture").digest()).decode()
        entry = {"name": name, "version": self.version, "dist": {"integrity": integrity}}
        def response(data):
            return io.BytesIO(json.dumps(data).encode())
        def check(visibility, packument):
            with patch.object(sdk, "build_opener") as opener:
                opener.return_value.open.side_effect = [visibility, packument]
                return sdk.npm_integrity(name, self.version, "fixture")
        self.assertEqual(check(response({"visibility": "private"}),
                               response({"name": name, "versions": {self.version: entry}})), integrity)
        self.assertIsNone(check(response({"visibility": "private"}), response({"name": name, "versions": {}})))
        for state in ("public", "internal"):
            with self.assertRaises(ValueError):
                check(response({"visibility": state}), response({"name": name, "versions": {}}))
        for status in (301, 302, 401, 403, 404):
            for position in (0, 1):
                failure = HTTPError("https://example.invalid", status, "fixture", {}, None)
                with self.assertRaises(HTTPError):
                    if position == 0:
                        check(failure, None)
                    else:
                        check(response({"visibility": "private"}), failure)
        self.assertIsNone(sdk.NoRedirect().redirect_request(None, None, 302, "", {}, "https://example.invalid"))
        entry["dist"]["integrity"] = None
        with self.assertRaises(ValueError):
            check(response({"visibility": "private"}),
                  response({"name": name, "versions": {self.version: entry}}))

    @patch.dict(os.environ, {"GH_TOKEN":"fixture"})
    def test_registry_retry_can_only_reuse_identical_integrity(self):
        _, (filename,) = self.profile["npm"]
        (self.root / filename).write_bytes(b"fixture")
        expected = "sha512-" + base64.b64encode(hashlib.sha512(b"fixture").digest()).decode()
        pushed = []
        def check(values, allow=True):
            remote = iter(values)
            sdk.publish_npm(self.root, self.repo, self.version, allow, read=lambda *_: next(remote),
                            run=lambda *a, **k: pushed.append(True), sleep=lambda _: None)
        check([None, expected])
        check([expected])
        self.assertEqual(pushed, [True])
        with self.assertRaises(ValueError): check(["sha512-conflict"])
        with self.assertRaises(ValueError): check([None], False)
        self.assertEqual(pushed, [True])
        check([None, None, expected])
        self.assertEqual(pushed, [True, True])
        with self.assertRaises(ValueError): check([None, "sha512-conflict"])
        with self.assertRaises(ValueError): check([None, None, None, None, None])
        self.assertEqual(pushed, [True, True, True, True])
        for remote in (None, expected):
            sdk.publish_npm(self.root, self.repo, self.version, False, preflight=True,
                            read=lambda *_: remote, run=Mock(side_effect=AssertionError("unexpected write")))
        with self.assertRaises(ValueError):
            sdk.publish_npm(self.root, self.repo, self.version, False, preflight=True,
                            read=lambda *_: "conflict", run=Mock(side_effect=AssertionError("unexpected write")))


if __name__ == "__main__":
    unittest.main()
