"""Stage and verify registered portable Python/npm SDKs for selected releases."""

import base64
import hashlib
import hmac
import json
import os
from email.parser import BytesParser
from pathlib import Path, PurePosixPath
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import HTTPRedirectHandler, Request, build_opener
import zipfile


REGISTRY = "https://npm.pkg.github.com"


class SdkPolicyError(ValueError):
    """Only fixed, source-controlled policy messages may reach CI logs."""


def require(condition, message):
    if not condition:
        raise SdkPolicyError(message)


def profile(repo, version):
    require(re.fullmatch(r"(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)", version), "Invalid version")
    # Same trusted naming contract is copied with the .NET deployment tool.
    path = Path(__file__).resolve().with_name("sdk-profiles.json")
    if not path.is_file():
        path = path.parent.parent / "Deployment/sdk-profiles.json"
    profiles = json.loads(path.read_text())
    require(repo in profiles, "Unknown service SDK profile")
    return {kind: (entry["name"], [name.replace("{version}", version) for name in entry["files"]])
            for kind, entry in profiles[repo].items()}


def unique_json(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "Duplicate JSON property")
        result[key] = value
    return result


def metadata(path, member):
    # Read a bounded manifest only. Never extract a candidate into a trusted job.
    if path.suffix == ".whl":
        with zipfile.ZipFile(path) as wheel:
            found = [i for i in wheel.infolist() if i.filename == member]
            require(len(found) == 1 and found[0].file_size <= 1024**2, "Invalid wheel metadata")
            return wheel.read(found[0])
    found = None
    npm = member == "package/package.json"
    seen = {}
    with tarfile.open(path, "r|gz") as archive:
        for index, item in enumerate(archive):
            name = PurePosixPath(item.name)
            require(index < 2000 and not name.is_absolute() and ".." not in name.parts and
                    (item.isfile() or item.isdir()) and item.size <= 16 * 1024**2, "Unexpected archive entry")
            if npm:
                # The verified name must be the same name npm can unpack.
                # Reject alias spellings, case collisions, special/extended
                # headers and file/directory conflicts instead of normalizing.
                parts = item.name.split("/")
                require(parts[0] == "package" and (len(parts) > 1 or item.isdir()) and
                        all(re.fullmatch(r"[A-Za-z0-9._@+-]+", part) and part not in (".", "..") and
                            not part.endswith(".") for part in parts) and
                        item.type in (tarfile.REGTYPE, tarfile.AREGTYPE, tarfile.DIRTYPE) and
                        not item.pax_headers and item.offset_data - item.offset == 512,
                        "Noncanonical npm archive path or header")
                key = item.name.lower()
                require(key not in seen, "Duplicate npm archive path")
                seen[key] = item.isdir()
            if item.name == member:
                require(found is None and item.isfile() and item.size <= 1024**2, "Invalid package metadata")
                found = archive.extractfile(item).read()
    if npm:
        for key in seen:
            parts = key.split("/")
            require(all(seen.get("/".join(parts[:index]), True) for index in range(1, len(parts))),
                    "Conflicting npm archive file and directory")
    require(found is not None, "Missing package metadata")
    return found


def verify(directory, repo, version):
    packages = profile(repo, version)
    for kind, (name, names) in packages.items():
        paths = [directory / filename for filename in names]
        if not any(path.exists() for path in paths):
            continue
        require(all(path.is_file() and not path.is_symlink() and 0 < path.stat().st_size <= 16 * 1024**2
                    for path in paths), "Incomplete SDK package set")
        for path in paths:
            if kind == "npm":
                data = json.loads(metadata(path, "package/package.json"), object_pairs_hook=unique_json)
                require(data["name"] == name and data["version"] == version and
                        data["publishConfig"] == {"registry": REGISTRY, "access": "restricted"} and
                        data.get("repository") == {"type": "git", "url": "git+https://github.com/" + repo + ".git",
                                                   "directory": "sdk/typescript"}, "Unexpected npm identity, registry or source repository")
            else:
                root = name.replace("-", "_") + "-" + version
                member = root + (".dist-info/METADATA" if path.suffix == ".whl" else "/PKG-INFO")
                data = BytesParser().parsebytes(metadata(path, member))
                require(data.get_all("Version") == [version] and data.get_all("Name") == [name], "Unexpected Python identity")


def stage(directory, repo, version):
    source = Path.cwd()
    with tempfile.TemporaryDirectory() as temp:
        dest = Path(temp)
        # Version stamping takes place in a private checkout. The deployment build sees the pristine tag.
        checkout = dest / "source"
        sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
        subprocess.run(["git", "clone", "--local", "--no-checkout", str(source), str(checkout)], check=True)
        subprocess.run(["git", "checkout", "--detach", sha], cwd=checkout, check=True)
        source = checkout
        manifest = source / ".github/release/sdk-packages.json"
        expected_kinds = {kind for kind, package_file in {
            "python": source / "sdk/python/pyproject.toml",
            "npm": source / "sdk/typescript/package.json",
        }.items() if package_file.is_file()}
        if not manifest.exists():
            require(not expected_kinds, "SDK package manifest required for selected tag")
            return
        packages = profile(repo, version)
        selected = json.loads(manifest.read_text(), object_pairs_hook=unique_json)
        require(isinstance(selected, dict) and selected and set(selected) == expected_kinds and
                all(name == packages[kind][0] for kind, name in selected.items()), "Invalid or incomplete SDK manifest")
        dest = dest / "packages"
        dest.mkdir()
        for kind in selected:
            package, names = packages[kind]
            if kind == "python":
                version_file = source / "sdk/python" / package.replace("-", "_") / "_version.py"
                version_file.write_text(f'__version__ = "{version}"\n')
                script = "check-python-sdk.sh"
            else:
                subprocess.run(["npm", "version", version, "--no-git-tag-version", "--ignore-scripts", "--allow-same-version"],
                               cwd=source / "sdk/typescript", check=True)
                script = "check-typescript-sdk.sh"
            subprocess.run(["bash", str(source / ".github/ci" / script)], cwd=source, check=True,
                           env={**os.environ, "SDK_ARTIFACT_DIR": str(dest)})
        expected = {filename for kind in selected for filename in packages[kind][1]}
        require({p.name for p in dest.iterdir()} == expected, "Wrong staged SDK artifacts")
        verify(dest, repo, version)
        for filename in sorted(expected):
            require(not (directory / filename).exists(), "Existing candidate asset")
            shutil.copyfile(dest / filename, directory / filename)


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def npm_integrity(name, version, token):
    # Missing package and inaccessible package are indistinguishable on 404.
    # Require an independently confirmed private package and a readable
    # packument; only an absent version in that document authorizes a push.
    package = quote(name.split("/")[-1], safe="")
    visibility = Request("https://api.github.com/orgs/FullHouseDevelopment/packages/npm/" + package,
                         headers={"Authorization": "Bearer " + token, "Accept": "application/vnd.github+json"})
    with build_opener(NoRedirect()).open(visibility, timeout=30) as reply:
        require(json.load(reply)["visibility"] == "private", "Private GitHub npm package required")
    request = Request(REGISTRY + "/" + quote(name, safe="@"),
                      headers={"Authorization": "Bearer " + token, "Accept": "application/json"})
    with build_opener(NoRedirect()).open(request, timeout=30) as reply:
        document = json.load(reply)
    require(document.get("name") == name and isinstance(document["versions"], dict), "Registry identity mismatch")
    versions = document["versions"]
    if version not in versions:
        return None
    entry = versions[version]
    require(entry["name"] == name and entry["version"] == version, "Registry identity mismatch")
    integrity = entry["dist"]["integrity"]
    require(isinstance(integrity, str) and re.fullmatch(r"sha512-[A-Za-z0-9+/]{86}==", integrity),
            "Registry integrity missing or invalid")
    return integrity


def publish_npm(directory, repo, version, allow_push, *, preflight=False, read=npm_integrity,
                run=subprocess.run, sleep=time.sleep):
    name, (filename,) = profile(repo, version)["npm"]
    tarball = directory / filename
    if not tarball.exists():
        return
    token = os.environ["GH_TOKEN"]
    expected = "sha512-" + base64.b64encode(hashlib.sha512(tarball.read_bytes()).digest()).decode()
    integrity = read(name, version, token)
    if preflight and integrity is None:
        return
    if integrity is None and allow_push:
        with tempfile.TemporaryDirectory() as temp:
            config = Path(temp) / "registry.npmrc"
            config.write_text("@fullhousedevelopment:registry=https://npm.pkg.github.com\n"
                              "//npm.pkg.github.com/:_authToken=${NODE_AUTH_TOKEN}\n")
            run(["npm", "publish", str(tarball.resolve()), "--ignore-scripts", "--access=restricted",
                 "--registry=" + REGISTRY, "--userconfig=" + str(config)], cwd=temp, check=False,
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env={**os.environ, "NODE_AUTH_TOKEN": token})
        # A missing version can be eventual consistency. Never retry a write
        # here, nor retry a conflicting digest or unauthorized response.
        for delay in (0, 1, 2, 4):
            if delay:
                sleep(delay)
            integrity = read(name, version, token)
            if integrity is not None:
                break
    require(isinstance(integrity, str) and hmac.compare_digest(integrity, expected), "Registry package missing or conflicting")


if __name__ == "__main__":
    try:
        mode, path, repo, version = sys.argv[1:]
        root = Path(path).resolve()
        if mode == "stage":
            stage(root, repo, version)
        elif mode == "verify":
            verify(root, repo, version)
        elif mode in ("publish-npm", "verify-npm", "preflight-npm"):
            publish_npm(root, repo, version, mode == "publish-npm", preflight=mode == "preflight-npm")
        else:
            raise ValueError("Invalid mode")
    except Exception as error:
        # Keep server responses, package bodies, environment variables and credentials out of CI logs.
        diagnostic = str(error) if isinstance(error, SdkPolicyError) else type(error).__name__
        if isinstance(error, HTTPError):
            diagnostic = f"Registry HTTP {error.code}; verify private package visibility and credentials"
        print("SDK artifact operation failed:", diagnostic, file=sys.stderr)
        sys.exit(1)
