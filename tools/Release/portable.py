"""Stage and verify the two services' Python/npm packages for selected releases."""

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
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import HTTPRedirectHandler, Request, build_opener
import zipfile


REGISTRY = "https://npm.pkg.github.com"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def profile(repo, version):
    require(repo in {"FullHouseDevelopment/FullHouse.Auth", "FullHouseDevelopment/FullHouse.Billing"}, "Unknown service")
    require(re.fullmatch(r"(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)", version), "Invalid version")
    service = repo.split(".")[-1].lower()
    dist = "fullhouse_" + service
    return {
        "python": ("fullhouse-" + service, [f"{dist}-{version}-py3-none-any.whl", f"{dist}-{version}.tar.gz"]),
        "npm": ("@fullhousedevelopment/" + service, [f"fullhousedevelopment-{service}-{version}.tgz"]),
    }


def metadata(path, member):
    # Read a bounded manifest only. Never extract a candidate into a trusted job.
    if path.suffix == ".whl":
        with zipfile.ZipFile(path) as wheel:
            found = [i for i in wheel.infolist() if i.filename == member]
            require(len(found) == 1 and found[0].file_size <= 1024**2, "Invalid wheel metadata")
            return wheel.read(found[0])
    found = None
    with tarfile.open(path, "r|gz") as archive:
        for index, item in enumerate(archive):
            name = PurePosixPath(item.name)
            require(index < 2000 and not name.is_absolute() and ".." not in name.parts and
                    (item.isfile() or item.isdir()) and item.size <= 16 * 1024**2, "Unexpected archive entry")
            if item.name == member:
                require(found is None and item.isfile() and item.size <= 1024**2, "Invalid package metadata")
                found = archive.extractfile(item).read()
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
                data = json.loads(metadata(path, "package/package.json"))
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
    manifest = source / ".github/release/sdk-packages.json"
    packages = profile(repo, version)
    expected_kinds = {kind for kind, package_file in {
        "python": source / "sdk/python/pyproject.toml",
        "npm": source / "sdk/typescript/package.json",
    }.items() if package_file.is_file()}
    if not manifest.exists():
        require(not expected_kinds, "SDK package manifest required for selected tag")
        return
    selected = json.loads(manifest.read_text())
    require(isinstance(selected, dict) and selected and set(selected) == expected_kinds and
            all(name == packages[kind][0] for kind, name in selected.items()), "Invalid or incomplete SDK manifest")
    with tempfile.TemporaryDirectory() as temp:
        dest = Path(temp)
        # Version stamping takes place in a private checkout. The deployment build sees the pristine tag.
        checkout = dest / "source"
        sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
        subprocess.run(["git", "clone", "--local", "--no-checkout", str(source), str(checkout)], check=True)
        subprocess.run(["git", "checkout", "--detach", sha], cwd=checkout, check=True)
        source = checkout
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
    url = REGISTRY + "/" + quote(name, safe="@")
    request = Request(url, headers={"Authorization": "Bearer " + token, "Accept": "application/json"})
    try:
        with build_opener(NoRedirect()).open(request, timeout=30) as reply:
            document = json.load(reply)
    except HTTPError as error:
        if error.code == 404:
            return None
        raise
    # Existing GitHub Packages may have visibility independent of their repository.
    package = quote(name.split("/")[-1], safe="")
    visibility = Request("https://api.github.com/orgs/FullHouseDevelopment/packages/npm/" + package,
                         headers={"Authorization": "Bearer " + token, "Accept": "application/vnd.github+json"})
    with build_opener(NoRedirect()).open(visibility, timeout=30) as reply:
        require(json.load(reply)["visibility"] == "private", "Private GitHub npm package required")
    versions = document["versions"]
    if version not in versions:
        return None
    entry = versions[version]
    require(entry["name"] == name and entry["version"] == version, "Registry identity mismatch")
    return entry["dist"]["integrity"]


def publish_npm(directory, repo, version, allow_push, *, read=npm_integrity, run=subprocess.run):
    name, (filename,) = profile(repo, version)["npm"]
    tarball = directory / filename
    if not tarball.exists():
        return
    token = os.environ["GH_TOKEN"]
    expected = "sha512-" + base64.b64encode(hashlib.sha512(tarball.read_bytes()).digest()).decode()
    integrity = read(name, version, token)
    if integrity is None and allow_push:
        with tempfile.TemporaryDirectory() as temp:
            config = Path(temp) / "registry.npmrc"
            config.write_text("@fullhousedevelopment:registry=https://npm.pkg.github.com\n"
                              "//npm.pkg.github.com/:_authToken=${NODE_AUTH_TOKEN}\n")
            run(["npm", "publish", str(tarball.resolve()), "--ignore-scripts", "--access=restricted",
                 "--registry=" + REGISTRY, "--userconfig=" + str(config)], cwd=temp, check=False,
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env={**os.environ, "NODE_AUTH_TOKEN": token})
        integrity = read(name, version, token)
    require(isinstance(integrity, str) and hmac.compare_digest(integrity, expected), "Registry package missing or conflicting")


if __name__ == "__main__":
    try:
        mode, path, repo, version = sys.argv[1:]
        root = Path(path).resolve()
        if mode == "stage":
            stage(root, repo, version)
        elif mode == "verify":
            verify(root, repo, version)
        elif mode in ("publish-npm", "verify-npm"):
            publish_npm(root, repo, version, mode == "publish-npm")
        else:
            raise ValueError("Invalid mode")
    except Exception as error:
        # Keep server responses, package bodies, environment variables and credentials out of CI logs.
        print("SDK artifact operation failed:", type(error).__name__, file=sys.stderr)
        sys.exit(1)
