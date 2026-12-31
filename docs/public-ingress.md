# Public ingress: explicit routes, private by default

A service being reachable on the Docker backend or local loopback does not
make its endpoints public. Authentication is not an ingress boundary: a 401
from the Billing privacy participant means the request reached its backend.
The tunnel must not point at the application listener.

## Reviewed architecture

```text
Public HTTPS -> Cloudflare company-tunnel -> 127.0.0.1:8088 (Nginx public allowlist)
                                             | permitted exact method/path only
                                             v
                                      127.0.0.1:8083 (Billing)
Phase 1 private gateway -> Docker fullhouse-backend -> Billing (unchanged)
```

The policy format is service-independent. New public services must register a
reviewed policy and reserved loopback listener before becoming public. The
first policy is Billing, derived from the v0.3.0 API in
`src/FullHouse.Billing/Program.cs` (release commit
`ba848bc55e7f1ae4802e5dffbb937388f6580a2f`). Auth's existing public OIDC,
static resources and protected admin route are not moved by this change:
Auth needs a separately reviewed route contract and login/logout browser
rehearsal before migration. APT is not changed.

| Method | Path |
| --- | --- |
| GET | /health |
| GET | /v1/products |
| POST | /v1/checkout |
| POST | /v1/portal |
| GET | /v1/subscriptions |
| GET | /v1/entitlements/{productId} |
| POST | /v1/webhooks/stripe |
| GET | /v1/digital/catalog |
| POST | /v1/digital/intents |
| GET | /v1/digital/purchases |
| GET | /v1/digital/purchases/{purchaseGuid} |
| POST | /v1/digital/play/verify |
| POST | /v1/webhooks/google-play |

No implicit HEAD/OPTIONS, wildcard, regex from the operator, prefix, or catch-all
route is permitted. Parameters are explicitly expanded into concrete canonical segments, except
for the single reviewed Billing customer purchase lookup. Its fixed renderer
accepts one canonical lowercase GUID segment only; no operator-supplied regex.
Review every product ID before adding it. Digital fulfillment and privacy
remain private; the Google Play webhook still requires authenticated Pub/Sub
and provider verification, and customer routes still enforce token and
ownership checks.
Unknown products, paths, methods, case variants, extra slashes, encodings,
dot segments and direct privacy participant endpoints are denied. A future
route is private until explicitly reviewed and allowed. Do not repurpose
previously approved method/path pairs for private semantics. A URL's query
string is preserved; it does not select an ingress route. Application
authentication, authorization, input validation, and Stripe signature
verification remain mandatory. Requests and bodies are forwarded unchanged
except for proxy identity and routing-override headers; the upstream sees the
local proxy's IP rather than a client-supplied IP. No cache or upstream
internal redirects are enabled. These guarantees apply to traffic arriving at
the guard, not to independent listeners or external tunnel bypasses.

## One-time cutover of an already running Billing v0.3.0

Do this only from a reviewed merged CommonWork revision, with no deployment
running. No image rebuild, database changes, feature enablement, Auth restart,
or Phase 1 restart is needed. The operator owns the remotely managed
Cloudflare route and verifies the approved product IDs. In the current
acceptance deployment the approved ID is `acceptance`; substitute the actual
reviewed set if different. Do not source or print runtime.env.

On the workstation, from the reviewed checkout (use the existing trusted VPS
SSH destination/key):

```bash
policy_dir="$HOME/fullhouse-public-ingress"
umask 077
mkdir -p "$policy_dir"
cp deploy/public-ingress.py "$policy_dir/"
cp deploy/public-ingress/billing.json "$policy_dir/"
python3 "$policy_dir/public-ingress.py" render "$policy_dir/billing.json" \
    --parameter productId=acceptance
rsync -av \
    "$policy_dir/" fullhouse-vps:fullhouse-public-ingress/
```

On the VPS, stage the reviewed utility as root-owned, then install and test
the loopback listener (Nginx is already installed on the current host):

```bash
sudo install -d -o root -g root -m 0700 /usr/local/libexec/fullhouse-public-ingress
sudo install -o root -g root -m 0600 \
    ~/fullhouse-public-ingress/{public-ingress.py,billing.json} \
    /usr/local/libexec/fullhouse-public-ingress/
sudo python3 /usr/local/libexec/fullhouse-public-ingress/public-ingress.py \
    install /usr/local/libexec/fullhouse-public-ingress/billing.json \
    --parameter productId=acceptance
```

Installation serializes changes, refuses a busy initial listener or unmanaged
file, writes only `/etc/nginx/conf.d/fullhouse-billing-public.conf`, checks
Nginx syntax, reloads gracefully and checks health plus denials with the exact
policy fingerprint. An unsuccessful install restores the previous managed
file (or removes the new file) and reloads the previous configuration.
Existing Auth/Billing containers and APT site are not changed. For a fresh
host where Billing has not started yet, add `--boundary-only` to install and
initial verification, then require full verification after deployment.
Use full verification for the already-running stack.

**Only after local verification passes**, use Cloudflare Zero Trust → Tunnels →
company-tunnel → Published application routes. Change only
`billing.full-house.dev`'s HTTP origin from `http://127.0.0.1:8083` to
`http://127.0.0.1:8088`. Preserve the hostname and canonical Host header, TLS
at the edge, webhook delivery, and all other routes. Ensure there are no other
published hostnames, wildcard routes, or public origin ports reaching 8083;
disable caching for this API, and do not rewrite paths or methods at the edge.
Do not rotate a tunnel token or modify the service credential. This is a
remotely managed tunnel, so a host-side Nginx install cannot change this
setting. If the external check fails, keep the guarded origin or disable the
public route while resolving it; do not revert to direct application exposure.

From the workstation, verify the real HTTPS route:

```bash
python3 "$HOME/fullhouse-public-ingress/public-ingress.py" \
    verify "$HOME/fullhouse-public-ingress/billing.json" \
    --parameter productId=acceptance --public
```

A successful probe checks the exact policy fingerprint and HTTP 404 for the
known private paths, unknown future-path sentinel, and unapproved product,
and HTTP 200 on health. The fingerprint is an operational identifier, not
an authentication credential or cryptographic attestation by itself.
The private gateway continues using the unchanged backend network; rerun the
existing Phase 1 read-only acceptance preflight **only after** external
verification succeeds. Normal authenticated API and signed Stripe webhook
acceptance remain part of the service's acceptance tests.

## Future changes and deployment gates

- Every public route change requires a reviewed policy diff and real Nginx
  integration tests. Do not auto-import all application routes as public.
- An approved new product ID requires adding exactly that ID to the explicit
  install/verify parameter list (repeat `--parameter productId=...` for all
  approved IDs). Maintain that list in reviewed operator configuration.
  Never allow a whole parameter namespace as a shortcut.
- The updated Billing receiver (install together with
  `deploy/check-public-boundary.sh`, following the normal reviewed receiver
  tool update procedure) rejects missing ingress before migrations/backups/
  container mutation and checks it again before release promotion.
  The existing VPS receiver must be updated out of band to gain this gate.
  The network boundary itself works immediately after cutover, irrespective
  of receiver version.
- Treat tunnel routing as part of the boundary. Regularly verify the external
  exact fingerprint and inspect tunnel routes/loopback bindings; a new
  direct-origin route would bypass Nginx. Use the same architecture for future
  API services. Do not migrate Auth without preserving approved OIDC flows,
  assets and admin Access restrictions.
- Never edit a generated config by hand; install a reviewed policy instead.

CI starts real Nginx and a deliberately permissive test backend which returns
200 even for private and unknown endpoints. It asserts both the response and
that denied requests never reach that backend, checks the complete Billing
allowlist, preserves signed webhook bodies and auth headers, strips common
routing-override headers and blocks upstream internal redirects. Receiver
lifecycle fixtures also verify that a direct 401 or an unmarked 404 blocks
deployment before state changes. No production service is contacted in CI.
