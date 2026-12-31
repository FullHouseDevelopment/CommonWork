#!/usr/bin/env python3
"""Render, install and verify reviewed public HTTP route allowlists.

No application credentials, Docker manipulation or tunnel API access.
Only explicit canonical method/path pairs may reach the loopback upstream.
"""
import argparse
import contextlib
import fcntl
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import socket
import stat
import subprocess
import sys
import tempfile
import time

HEADER = "X-FullHouse-Public-Ingress"
RESERVED_PROBE = "/fullhouse-unlisted-probe"
# This single reviewed dynamic route is a canonical, lowercase GUID, never
# an operator-supplied pattern or a general wildcard.
PURCHASE_ROUTE = ("GET", "/v1/digital/purchases/{purchaseGuid}")
PURCHASE_GUID = "-".join("[0-9a-f]" * n for n in (8, 4, 4, 4, 12))
PURCHASE_PATTERN = "/v1/digital/purchases/" + PURCHASE_GUID
MANAGED = "# Managed by CommonWork public-ingress.py; do not edit.\n"
METHODS = frozenset(("GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"))
SEGMENT = re.compile(r"[A-Za-z0-9][A-Za-z0-9._~-]{0,127}\Z")
PARAM = re.compile(r"\{([A-Za-z][A-Za-z0-9]*)\}\Z")
SERVICE = re.compile(r"[a-z][a-z0-9-]{0,31}\Z")
HOST = re.compile(r"(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\Z")
FIELDS = {"version", "service", "host", "listen_port", "upstream_port",
          "health_path", "routes", "deny_probes"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def strict_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "Duplicate JSON key")
        result[key] = value
    return result


def path_segments(path, allow_parameters=False):
    require(isinstance(path, str) and path.startswith("/") and len(path) <= 1024,
            "Expected canonical absolute path")
    if path == "/":
        return []
    parts = path[1:].split("/")
    require(all(SEGMENT.fullmatch(x) or (allow_parameters and PARAM.fullmatch(x))
                for x in parts), "Invalid path segment (wildcards, encodings and traversal forbidden)")
    return parts


def policy_from(raw, parameters):
    require(isinstance(raw, dict) and set(raw) == FIELDS and type(raw["version"]) is int
            and raw["version"] == 1, "Invalid policy schema/version")
    service, host = raw["service"], raw["host"]
    require(isinstance(service, str) and SERVICE.fullmatch(service), "Invalid service")
    require(isinstance(host, str) and len(host) <= 253 and HOST.fullmatch(host), "Invalid hostname")
    ports = [raw["listen_port"], raw["upstream_port"]]
    require(all(type(p) is int and 1024 <= p <= 65535 for p in ports)
            and ports[0] != ports[1], "Expected distinct unprivileged ports")
    values = {}
    for parameter in parameters:
        name, sep, value = parameter.partition("=")
        require(sep and re.fullmatch(r"[A-Za-z][A-Za-z0-9]*", name)
                and SEGMENT.fullmatch(value), "Expected --parameter name=canonical-segment")
        require(value not in values.setdefault(name, []), "Duplicate parameter value")
        values[name].append(value)
    require(isinstance(raw["routes"], list) and raw["routes"], "Empty route allowlist")
    used = set()
    routes = set()
    for entry in raw["routes"]:
        require(isinstance(entry, dict) and set(entry) == {"method", "path"},
                "Invalid route entry")
        method = entry["method"]
        require(isinstance(method, str) and method in METHODS, "Unsupported method")
        if (method, entry["path"]) == PURCHASE_ROUTE:
            require(service == "billing" and host == "billing.full-house.dev",
                    "Purchase GUID route is reserved for Billing")
            require(PURCHASE_ROUTE not in routes, "Duplicate purchase GUID route")
            routes.add(PURCHASE_ROUTE)
            continue
        parts = path_segments(entry["path"], True)
        require("{purchaseGuid}" not in parts, "Purchase GUID route is reserved")
        expanded = [""]
        for part in parts:
            param = PARAM.fullmatch(part)
            if param:
                name = param.group(1)
                require(name in values, f"Missing explicit values for {name}")
                used.add(name)
                segments = values[name]
            else:
                segments = [part]
            require(len(expanded) * len(segments) <= 10000, "Too many expanded routes")
            expanded = [prefix + "/" + segment for prefix in expanded for segment in segments]
        for path in expanded:
            path_segments(path or "/")
            require(path != RESERVED_PROBE, "Reserved verification probe cannot be allowed")
            pair = (method, path or "/")
            require(pair not in routes, "Duplicate expanded route")
            routes.add(pair)
    require(used == set(values), "Unused parameter")
    path_segments(raw["health_path"])
    require(("GET", raw["health_path"]) in routes, "Health GET must be explicitly permitted")
    require(isinstance(raw["deny_probes"], list) and raw["deny_probes"], "Require deny probes")
    probes = set()
    for probe in raw["deny_probes"]:
        require(isinstance(probe, str), "Invalid deny probe")
        path_segments(probe[:-1] if probe != "/" and probe.endswith("/") else probe)
        require(probe not in probes and all(path != probe for _, path in routes)
                and not (PURCHASE_ROUTE in routes and re.fullmatch(PURCHASE_PATTERN, probe)),
                "Deny probe conflicts with allowlist or is duplicated")
        probes.add(probe)
    require(len(routes) <= 10000, "Too many routes")
    return dict(raw, routes=sorted(routes), deny_probes=sorted(probes))


def fingerprint(policy):
    digest = hashlib.sha256(json.dumps(policy, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    return f'v1-{policy["service"]}-{digest}'


def render(policy):
    # Match the raw request URI, not just Nginx's normalized location URI.
    # The validated alphabet excludes Nginx syntax and regex metacharacters
    # other than "."; [.] avoids backslash interpretation by the nginx parser.
    variable = "$fullhouse_" + policy["service"].replace("-", "_") + "_allowed"
    rules = "\n".join(
        f"    ~^{method}:{PURCHASE_PATTERN if (method, path) == PURCHASE_ROUTE else path.replace('.', '[.]')}(?:[?].*)?$ 1;"
        for method, path in policy["routes"])
    return MANAGED + f"""map "$request_method:$request_uri" {variable} {{
    default 0;
{rules}
}}
server {{
    listen 127.0.0.1:{policy["listen_port"]} default_server;
    server_name {policy["host"]};
    server_tokens off;
    # Disable access logging (may include user identifiers or tokens).
    access_log off;
    add_header {HEADER} {fingerprint(policy)} always;
    add_header Cache-Control no-store always;

    if ($http_host != {policy["host"]}) {{ return 404; }}
    if ({variable} = 0) {{ return 404; }}

    location / {{
        proxy_pass http://127.0.0.1:{policy["upstream_port"]};
        proxy_http_version 1.1;
        proxy_intercept_errors off;
        proxy_cache off;
        proxy_next_upstream off;
        proxy_hide_header {HEADER};
        proxy_hide_header Cache-Control;
        proxy_ignore_headers X-Accel-Redirect X-Accel-Expires;
        proxy_set_header Host $host;
        proxy_set_header Connection "";
        proxy_set_header X-Forwarded-Host $host;
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Port 443;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header Forwarded "";
        proxy_set_header X-Forwarded-Prefix "";
        proxy_set_header X-Original-URL "";
        proxy_set_header X-Rewrite-URL "";
        proxy_set_header X-HTTP-Method-Override "";
        proxy_set_header X-HTTP-Method "";
        proxy_set_header X-Method-Override "";
    }}
}}
"""


def probe(policy, path, *, public=False, host=None, health=False):
    connection = (http.client.HTTPSConnection(policy["host"], timeout=8) if public else
                  http.client.HTTPConnection("127.0.0.1", policy["listen_port"], timeout=8))
    try:
        connection.request("GET", path, headers={"Host": host or policy["host"],
                                               "Cache-Control": "no-cache"})
        response = connection.getresponse()
        # Do not log bodies, headers containing credentials, or query parameters.
        marker = response.getheader(HEADER)
        require(marker == fingerprint(policy), "Public ingress marker missing or differs")
        require(response.status == (200 if health else 404),
                f"{path}: expected {'200' if health else '404'}, got {response.status}")
    finally:
        connection.close()


def verify(policy, *, public=False, boundary_only=False):
    paths = [*policy["deny_probes"], RESERVED_PROBE, RESERVED_PROBE + "?probe=1"]
    for path in paths:
        require(all(p != path.split("?")[0] for _, p in policy["routes"]),
                "Reserved verification probe is present in allowlist")
        probe(policy, path, public=public)
    if not public:
        probe(policy, policy["health_path"], host="unlisted.invalid")
    if not boundary_only:
        probe(policy, policy["health_path"], public=public, health=True)


def atomic_write(path, contents):
    # Filename deliberately does not match the conf.d/*.conf include glob.
    fd, filename = tempfile.mkstemp(prefix=".fullhouse-ingress-", dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(contents)
            stream.flush()
            os.fsync(stream.fileno())
        os.chmod(filename, 0o644)
        os.replace(filename, path)
    finally:
        with contextlib.suppress(FileNotFoundError):
            os.unlink(filename)


def nginx_check():
    subprocess.run(["nginx", "-t"], check=True, timeout=30)


def nginx_reload():
    subprocess.run(["systemctl", "reload", "nginx"], check=True, timeout=30)


def wait_verify(policy, *, boundary_only=False):
    for attempt in range(10):
        try:
            verify(policy, boundary_only=boundary_only)
            return
        except (OSError, http.client.HTTPException, ValueError):
            if attempt == 9:
                raise
            time.sleep(1)


def install(policy, *, boundary_only=False):
    require(os.geteuid() == 0, "Installation requires root")
    install_config(policy, Path("/etc/nginx/conf.d"), Path("/run/fullhouse-public-ingress.lock"),
                   boundary_only=boundary_only)


def install_config(policy, directory, lock_path, *, boundary_only=False):
    require(directory.is_dir() and not directory.is_symlink(), "Missing nginx conf.d")
    target = directory / f'fullhouse-{policy["service"]}-public.conf'
    with open(lock_path, "a", encoding="utf-8") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        subprocess.run(["systemctl", "is-active", "--quiet", "nginx"], check=True)
        nginx_check()
        old = None
        if target.exists() or target.is_symlink():
            st = target.lstat()
            require(stat.S_ISREG(st.st_mode) and st.st_uid == 0 and not st.st_mode & 0o022,
                    "Refusing to overwrite an unmanaged or unsafe config")
            old = target.read_bytes()
            require(old.startswith(MANAGED.encode()), "Refusing to overwrite an unmanaged config")
        else:
            # Do not take over a port already serving another application.
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", policy["listen_port"]))
        candidate = render(policy).encode()
        if old == candidate:
            wait_verify(policy, boundary_only=boundary_only)
            return
        atomic_write(target, candidate)
        reload_attempted = False
        try:
            nginx_check()
            reload_attempted = True
            nginx_reload()
            wait_verify(policy, boundary_only=boundary_only)
        except BaseException:
            if old is None:
                target.unlink()
            else:
                atomic_write(target, old)
            if reload_attempted:
                nginx_check()
                nginx_reload()
            raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["render", "install", "verify"])
    parser.add_argument("policy", type=Path)
    parser.add_argument("--parameter", action="append", default=[],
                        help="Explicit reviewed template segment, e.g. productId=acceptance")
    parser.add_argument("--public", action="store_true", help="Verify actual HTTPS tunnel route")
    parser.add_argument("--boundary-only", action="store_true",
                        help="Skip health probe for a not-yet-deployed application")
    args = parser.parse_args()
    require(not args.public or args.command == "verify", "--public only applies to verify")
    require(not args.boundary_only or args.command != "render", "--boundary-only is for install/verify")
    policy = policy_from(json.loads(args.policy.read_text(), object_pairs_hook=strict_object),
                         args.parameter)
    if args.command == "render":
        print(render(policy), end="")
    else:
        if args.command == "install":
            install(policy, boundary_only=args.boundary_only)
        else:
            verify(policy, public=args.public, boundary_only=args.boundary_only)
        print(f"PASS: {policy['service']} ingress {fingerprint(policy)} "
              f"({'public HTTPS' if args.public else 'local loopback'})")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.SubprocessError, http.client.HTTPException) as exc:
        print(f"BLOCKED: {exc}", file=sys.stderr)
        sys.exit(1)
