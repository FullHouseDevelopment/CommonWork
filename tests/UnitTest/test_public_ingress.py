"""Contract tests and a real Nginx -> permissive HTTP backend rehearsal."""
import copy
import http.client
import http.server
import importlib.util
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("public_ingress", ROOT / "deploy/public-ingress.py")
ingress = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(ingress)
BILLING = json.loads((ROOT / "deploy/public-ingress/billing.json").read_text())


def policy(*params, raw=None):
    return ingress.policy_from(copy.deepcopy(raw if raw is not None else BILLING), list(params))


class PolicyTests(unittest.TestCase):
    def test_exact_reviewed_routes(self):
        p = policy("productId=acceptance")
        self.assertEqual(set(p["routes"]), {
            ("GET", "/health"), ("GET", "/v1/products"),
            ("POST", "/v1/checkout"), ("POST", "/v1/portal"),
            ("GET", "/v1/subscriptions"), ("GET", "/v1/entitlements/acceptance"),
            ("POST", "/v1/webhooks/stripe"),
            ("GET", "/v1/digital/catalog"), ("POST", "/v1/digital/intents"),
            ("GET", "/v1/digital/purchases"), ingress.PURCHASE_ROUTE,
            ("POST", "/v1/digital/play/verify"), ("POST", "/v1/webhooks/google-play")
        })
        other = policy("productId=acceptance", "productId=other.product")
        self.assertIn(("GET", "/v1/entitlements/other.product"), other["routes"])
        self.assertNotEqual(ingress.fingerprint(p), ingress.fingerprint(other))
        self.assertEqual(ingress.fingerprint(other),
                         ingress.fingerprint(policy("productId=other.product", "productId=acceptance")))
        self.assertIn("other[.]product", ingress.render(other))

    def test_invalid_inputs(self):
        for path in ("/v1/*", "/v1/.*", "/v1/../health", "/v1/%70rivate", "/v1//health",
                     "/v1/health/", "/v1/health?foo=bar", "/v1/health#id", "/v1/health;return",
                     "/v1/health\n", "/v1/health\\admin", "/v1/{productId}suffix", "/v1/{unknown}"):
            with self.subTest(path=path):
                bad = copy.deepcopy(BILLING)
                bad["routes"].append({"method": "GET", "path": path})
                with self.assertRaises(ValueError):
                    policy("productId=acceptance", raw=bad)
        for args in ([], ["productId=*"], ["productId=.."], ["productId=a/b"],
                     ["productId=one", "productId=one"], ["productId=one", "extra=foo"]):
            with self.subTest(args=args), self.assertRaises(ValueError):
                policy(*args)
        for key, value in (("host", "example.org;"), ("service", "../billing"),
                           ("listen_port", 8083), ("listen_port", True), ("version", True)):
            bad = copy.deepcopy(BILLING)
            bad[key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                policy("productId=acceptance", raw=bad)
        bad = copy.deepcopy(BILLING)
        bad["routes"].append(bad["routes"][0])
        with self.assertRaises(ValueError):
            policy("productId=acceptance", raw=bad)
        for method, path in (("POST", "/v1/digital/purchases/{purchaseGuid}"),
                             ("GET", "/v1/private/{purchaseGuid}")):
            bad = copy.deepcopy(BILLING)
            bad["routes"].append({"method": method, "path": path})
            with self.assertRaises(ValueError):
                policy("productId=acceptance", raw=bad)
        bad = copy.deepcopy(BILLING)
        bad["host"] = "other.invalid"
        with self.assertRaises(ValueError):
            policy("productId=acceptance", raw=bad)
        bad = copy.deepcopy(BILLING)
        bad["deny_probes"].append("/v1/digital/purchases/01234567-89ab-cdef-0123-456789abcdef")
        with self.assertRaises(ValueError):
            policy("productId=acceptance", raw=bad)
        bad = copy.deepcopy(BILLING)
        bad["routes"].append({"method": "GET", "path": "/v1/privacy/capabilities"})
        with self.assertRaises(ValueError):
            policy("productId=acceptance", raw=bad)
        with self.assertRaises(ValueError):
            json.loads('{"version":1,"version":2}', object_pairs_hook=ingress.strict_object)

    def test_verify_requires_guard_marker_not_merely_404(self):
        class FakeResponse:
            status = 404
            def getheader(self, name):
                return None
        with patch.object(http.client, "HTTPConnection") as factory:
            factory.return_value.getresponse.return_value = FakeResponse()
            with self.assertRaisesRegex(ValueError, "marker"):
                ingress.verify(policy("productId=acceptance"))

    def test_atomic_write(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "managed.conf"
            ingress.atomic_write(path, b"old")
            ingress.atomic_write(path, b"new")
            self.assertEqual(path.read_bytes(), b"new")
            self.assertEqual(list(path.parent.iterdir()), [path])

    def test_install_rollback_and_unmanaged_protection(self):
        old_policy = policy("productId=acceptance")
        new_policy = policy("productId=acceptance", "productId=other.product")
        with tempfile.TemporaryDirectory() as temp:
            config_dir = Path(temp)
            target = config_dir / "fullhouse-billing-public.conf"
            lock = config_dir / "lock"
            target.write_bytes(b"unmanaged")
            # The real CLI requires root; this isolated private implementation
            # seam exercises transaction control with simulated system calls.
            with patch.object(ingress.subprocess, "run"), patch.object(ingress, "nginx_check"), \
                    patch.object(ingress, "nginx_reload") as reload, \
                    patch.object(ingress, "wait_verify", side_effect=ValueError("probe failed")):
                with self.assertRaises(ValueError):
                    ingress.install_config(new_policy, config_dir, lock)
                self.assertEqual(target.read_bytes(), b"unmanaged")
                reload.assert_not_called()
            # Fresh installation failure removes the candidate, reloads old
            # configuration, and does not leave a partially installed guard.
            target.unlink()
            with patch.object(ingress.subprocess, "run"), patch.object(ingress, "nginx_check"), \
                    patch.object(ingress, "nginx_reload") as reload, \
                    patch.object(ingress, "wait_verify", side_effect=ValueError("probe failed")), \
                    patch.object(ingress.socket, "socket"):
                with self.assertRaisesRegex(ValueError, "probe failed"):
                    ingress.install_config(old_policy, config_dir, lock)
                self.assertFalse(target.exists())
                self.assertEqual(reload.call_count, 2)


class Backend(http.server.BaseHTTPRequestHandler):
    # All endpoints return 200, even unknown/private ones. A proxy that
    # forwards any denied request therefore cannot pass the test by accident.
    def handle_any(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", "0")))
        self.server.requests.append((self.command, self.path, dict(self.headers), body))
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.send_header(ingress.HEADER, "spoofed-by-upstream")
        self.send_header("X-Accel-Redirect", "/v1/privacy/capabilities")
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(b"backend")

    do_GET = do_POST = do_HEAD = do_OPTIONS = do_DELETE = do_PATCH = do_PUT = handle_any
    def log_message(self, *args):
        pass


@unittest.skipUnless(shutil.which("nginx"), "Nginx unavailable; CI requires it")
class NginxTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        cls.backend = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Backend)
        cls.backend.requests = []
        cls.addClassCleanup(cls.backend.server_close)
        threading.Thread(target=cls.backend.serve_forever, daemon=True).start()
        cls.addClassCleanup(cls.backend.shutdown)
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        raw = dict(BILLING, listen_port=port, upstream_port=cls.backend.server_port)
        cls.policy = policy("productId=acceptance", "productId=other.product", raw=raw)
        base = Path(cls.temp.name)
        config = base / "nginx.conf"
        config.write_text(f"""
pid {base}/nginx.pid;
error_log {base}/error.log;
worker_processes 1;
events {{ worker_connections 128; }}
http {{
    client_body_temp_path {base}/body;
    proxy_temp_path {base}/proxy;
    fastcgi_temp_path {base}/fastcgi;
    uwsgi_temp_path {base}/uwsgi;
    scgi_temp_path {base}/scgi;
    {ingress.render(cls.policy)}
}}
""")
        subprocess.run(["nginx", "-t", "-c", str(config), "-p", str(base)], check=True)
        proc = subprocess.Popen(["nginx", "-c", str(config), "-p", str(base),
                                 "-g", "daemon off;"])
        def stop():
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
        cls.addClassCleanup(stop)
        for _ in range(50):
            try:
                ingress.verify(cls.policy)
                break
            except (OSError, ValueError):
                time.sleep(0.1)
        else:
            raise RuntimeError("Nginx never became ready: " + (base / "error.log").read_text())

    def request(self, method, path, host=None, body=None, headers=None):
        with_conn = http.client.HTTPConnection("127.0.0.1", self.policy["listen_port"], timeout=5)
        try:
            with_conn.request(method, path, body=body,
                              headers={"Host": host or self.policy["host"], **(headers or {})})
            resp = with_conn.getresponse()
            result = (resp.status, resp.getheader(ingress.HEADER), resp.read())
            return result
        finally:
            with_conn.close()

    def test_forward_exact_public_contract(self):
        for method, path in self.policy["routes"]:
            if (method, path) == ingress.PURCHASE_ROUTE:
                path = "/v1/digital/purchases/01234567-89ab-cdef-0123-456789abcdef"
            with self.subTest(method=method, path=path):
                body = b'{"a":"original body"}' if method == "POST" else None
                status, marker, payload = self.request(method, path + "?ref=x%2Fy", body=body,
                    headers={"Authorization": "Bearer synthetic-test", "Stripe-Signature": "synthetic",
                             "X-HTTP-Method-Override": "DELETE", "X-Original-URL": "/private",
                             "X-Forwarded-Proto": "http", "X-Forwarded-For": "1.2.3.4"})
                self.assertEqual((status, marker, payload), (200, ingress.fingerprint(self.policy), b"backend"))
                actual_method, actual_path, headers, actual_body = self.backend.requests[-1]
                self.assertEqual((actual_method, actual_path, actual_body),
                                 (method, path + "?ref=x%2Fy", body or b""))
                normalized = {k.lower(): v for k, v in headers.items()}
                self.assertEqual(normalized["authorization"], "Bearer synthetic-test")
                self.assertEqual(normalized["stripe-signature"], "synthetic")
                self.assertEqual(normalized["x-forwarded-proto"], "https")
                self.assertEqual(normalized["x-forwarded-for"], "127.0.0.1")
                self.assertNotIn("x-http-method-override", normalized)
                self.assertNotIn("x-original-url", normalized)

    def test_deny_without_reaching_backend(self):
        denied = [
            ("GET", "/v1/privacy"), ("GET", "/v1/privacy/"),
            ("GET", "/v1/privacy/capabilities"), ("POST", "/v1/privacy/operations"),
            ("GET", "/v1/new-private-feature"), ("GET", "/v1/products/new-private-feature"),
            ("GET", "/v1/entitlements/private"), ("GET", "/v1/entitlements/unknown"),
            ("GET", "/v1/entitlements/acceptance/private"), ("GET", "/v1/entitlements/otherXproduct"),
            ("GET", "/V1/products"), ("GET", "/v1/products/"), ("GET", "/v1/%70roducts"),
            ("GET", "/v1//products"), ("GET", "/v1/./products"),
            ("GET", "/v1/privacy/../products"), ("GET", "/v1/products%2f"),
            ("GET", "/v1/products;anything"),
            ("POST", "/v1/products"), ("GET", "/v1/checkout"), ("HEAD", "/health"),
            ("OPTIONS", "/v1/checkout"), ("DELETE", "/v1/products"),
            ("GET", "/v1/digital/fulfillment/birdy"),
            ("POST", "/v1/digital/fulfillment/birdy/01234567-89ab-cdef-0123-456789abcdef/ack"),
            ("POST", "/v1/digital/stripe/checkout/01234567-89ab-cdef-0123-456789abcdef"),
            ("GET", "/v1/digital/purchases/not-a-guid"),
            ("GET", "/v1/digital/purchases/01234567-89ab-cdef-0123-456789abcdeg"),
            ("GET", "/v1/digital/purchases/01234567-89ab-cdef-0123-456789abcdef/extra"),
            ("POST", "/v1/digital/purchases/01234567-89ab-cdef-0123-456789abcdef"),
            ("GET", "/v1/digital/purchases/%301234567-89ab-cdef-0123-456789abcdef"),
            ("GET", "/v1/digital/purchases/01234567-89AB-cdef-0123-456789abcdef"),
            ("GET", "/v1/webhooks/google-play")
        ]
        for method, path in denied:
            with self.subTest(method=method, path=path):
                count = len(self.backend.requests)
                status, marker, _ = self.request(method, path)
                self.assertEqual(status, 404)
                self.assertEqual(marker, ingress.fingerprint(self.policy))
                self.assertEqual(len(self.backend.requests), count)
        count = len(self.backend.requests)
        self.assertEqual(self.request("GET", "/health", host="other.invalid")[0], 404)
        self.assertEqual(len(self.backend.requests), count)


if __name__ == "__main__":
    if os.environ.get("REQUIRE_NGINX") and not shutil.which("nginx"):
        raise SystemExit("Required real Nginx binary unavailable")
    unittest.main(verbosity=2)
