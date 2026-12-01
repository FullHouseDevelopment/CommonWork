# Full House VPS provisioning and service deployment

Runbook for an operator starting with a freshly installed European OVHcloud VPS running Ubuntu LTS, including replacement of a lost host. This is an operator procedure, not a script to execute blindly. Complete each verification gate before continuing. Commands marked **workstation** run on the trusted operator's computer; commands marked **VPS** run in the SSH session unless otherwise specified. Replace placeholders with actual values; never commit credentials, private keys, database dumps or provider tokens.

The authoritative release protocol is [shared service deployment](service-deployment.md). The service contracts are [Auth deployment](https://github.com/FullHouseDevelopment/FullHouse.Auth/blob/develop/docs/deployment.md) and [Billing deployment](https://github.com/FullHouseDevelopment/FullHouse.Billing/blob/develop/docs/deployment.md). Use the corresponding reviewed main/tag versions once released; develop links are convenient for pre-release preparation only. This runbook does not authorize deploying unreviewed code or enabling live payments.

## 1. Target architecture and operator inventory

| Component | Intended configuration |
| --- | --- |
| VPS | European OVHcloud region; supported Ubuntu LTS, amd64 |
| Human admin | Individual SSH account with sudo (example: yaref92); not a CI identity |
| SSH | Direct VPS address, normally TCP 22; pinned host key |
| Public HTTPS | Cloudflare company-tunnel, no public origin HTTP listener |
| APT | Host loopback port 8081, reserved for existing package service |
| Auth | auth.full-house.dev -> 127.0.0.1:8082 -> container 8080 |
| Billing | billing.full-house.dev -> 127.0.0.1:8083 -> container 8080 |
| Database | Native PostgreSQL 18, separate databases and logins |
| Docker | Rootful Engine, Compose >= 2.24.4; fullhouse-backend, 172.30.240.0/24, gateway 172.30.240.1 |
| Release | Reviewed main, annotated tag, signed immutable image bundle, protected GitHub environments |

Record actual OS, region, IPv4/IPv6, SSH port, host key fingerprint, tunnel ID, storage, backup location, release tags and CommonWork pins in an operator inventory (no secrets). Check RAM and disk for concurrent service operation, image staging, backup, restoration and upgrades. No fixed resource sizing has been load-tested here. Keep the OVH console/rescue access available throughout.

If replacing an existing server, decide which data is authoritative and fence the old host before routing real traffic. Never initialize an empty realm as a substitute for restoring a live realm. A replacement that loses realm signing keys or subjects is an identity migration, not an ordinary redeployment.

## 2. First OVH login and personal account

**Workstation:** obtain the IP and initial account from the OVH control panel. Verify the SSH host fingerprint using the provider console (on the VPS: sudo ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub). Do not accept a changed key merely because a VPS was replaced.

~~~bash
ssh ubuntu@VPS_IP
~~~

If the OVH image specifies a different initial account, use that account. In the initial session:

~~~bash
whoami
sudo -v
cat /etc/os-release
uname -m
df -h
free -h
sudo adduser yaref92
sudo usermod -aG sudo yaref92
~~~

Choose a strong unique local password for sudo and store it securely. Do not grant passwordless sudo to the human account unless explicitly reviewed. On the workstation, generate a dedicated passphrase-protected key if needed:

~~~bash
ssh-keygen -t ed25519 -a 64 -f ~/.ssh/fullhouse-vps-admin
~~~

If password authentication is temporarily available for the new account, use ssh-copy-id -i ~/.ssh/fullhouse-vps-admin.pub yaref92@VPS_IP. Otherwise transfer only the public key using the working initial account:

~~~bash
# Workstation
scp ~/.ssh/fullhouse-vps-admin.pub ubuntu@VPS_IP:~/fullhouse-admin.pub

# VPS, initial session
sudo install -d -o yaref92 -g yaref92 -m 0700 /home/yaref92/.ssh
sudo install -o yaref92 -g yaref92 -m 0600 ~/fullhouse-admin.pub /home/yaref92/.ssh/authorized_keys
rm ~/fullhouse-admin.pub
~~~

The install command assumes a new account with no existing authorized_keys; append deliberately rather than overwriting on an existing account.

**Gate:** open a second workstation terminal, leaving the first session open:

~~~bash
ssh -o IdentitiesOnly=yes -i ~/.ssh/fullhouse-vps-admin yaref92@VPS_IP
whoami
sudo -v
sudo id
~~~

Confirm root via sudo. Optional workstation SSH config (chmod 600 ~/.ssh/config):

~~~sshconfig
Host fullhouse-vps
    HostName VPS_IP
    User yaref92
    IdentityFile ~/.ssh/fullhouse-vps-admin
    IdentitiesOnly yes
~~~

## 3. Patch and harden Ubuntu

**VPS, personal admin:**

~~~bash
sudo apt update
sudo apt upgrade
sudo apt install ca-certificates curl jq git openssl ufw unattended-upgrades rsync age
sudo timedatectl set-timezone UTC
timedatectl status
sudo dpkg-reconfigure -plow unattended-upgrades
systemctl list-timers 'apt-daily*'
~~~

Reboot when required, but first verify the personal login works and provider console is accessible. Check clock synchronization and package update policy; third-party packages may require separate upgrade planning.

Configure SSH in /etc/ssh/sshd_config.d/00-fullhouse-hardening.conf via sudoedit:

~~~sshconfig
PermitRootLogin no
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitEmptyPasswords no
~~~

OpenSSH uses the first obtained value for most options. Inspect other snippets and Match blocks (including cloud-init) and verify actual effective settings; do not assume the filename alone overrides them.

~~~bash
sudo sshd -t
sudo sshd -T | grep -E '^(permitrootlogin|pubkeyauthentication|passwordauthentication|kbdinteractiveauthentication|permitemptypasswords) '
sudo systemctl reload ssh
~~~

Open another fresh personal SSH session and verify sudo again before disabling the provider account. To retire ubuntu without deleting its files, use sudo vipw only if needed for inspection, and set its shell to /usr/sbin/nologin with sudo usermod -s /usr/sbin/nologin ubuntu; lock its password with sudo passwd -l ubuntu. Remove its authorized keys and sudo grants after reviewing cloud-init/provider recovery implications. Password locking alone is not a public-key access revocation. Do not perform this on an account you still need. Keep a documented console recovery route.

### Firewall

Confirm actual SSH port and IPv6 policy before enabling UFW. GitHub-hosted runners need direct SSH for the present deployment transport; do not restrict SSH to your home IP alone unless an approved runner/network design replaces it. Prefer key-only authentication and provider edge filtering where compatible. No public 80, 443, 5432, 8081–8083 or 9000 is needed for tunnel-based origin traffic.

~~~bash
sudo ufw default deny incoming
sudo ufw default allow outgoing
sudo ufw allow 22/tcp
sudo ufw enable
sudo ufw status verbose
sudo ss -lntup
~~~

Use the actual SSH port instead of 22 if changed. Test SSH from a new session. Docker-published ports can bypass UFW; bind every service explicitly to loopback and inspect Docker port mappings plus external IPv4/IPv6 reachability. Do not publish PostgreSQL. Review OVH network firewall separately; it does not replace host checks.

## 4. Install Docker and the shared network

Use the [official Ubuntu Docker Engine instructions](https://docs.docker.com/engine/install/ubuntu/). Confirm the Ubuntu release is supported. On a clean VPS (if conflicting packages already exist, review the upstream removal instructions before proceeding):

~~~bash
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
. /etc/os-release
printf 'Types: deb\nURIs: https://download.docker.com/linux/ubuntu\nSuites: %s\nComponents: stable\nArchitectures: %s\nSigned-By: /etc/apt/keyrings/docker.asc\n' "$VERSION_CODENAME" "$(dpkg --print-architecture)" | sudo tee /etc/apt/sources.list.d/docker.sources >/dev/null
sudo apt update
sudo apt install docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
sudo systemctl enable --now docker
sudo docker version
sudo docker compose version
sudo docker run --rm hello-world
~~~

Review the installed versions against the service minimum, security advisories and rehearsal evidence. Rootful Docker is effectively root access: keep Docker socket access limited to trusted administrators (prefer sudo docker over group membership). Never add CI deployment accounts to docker.

Inspect routes and existing networks for overlaps:

~~~bash
ip route
sudo docker network ls
sudo docker network inspect fullhouse-backend
~~~

On a new host only, if the network does not exist and the subnet is free:

~~~bash
sudo docker network create --driver bridge --subnet 172.30.240.0/24 --gateway 172.30.240.1 fullhouse-backend
sudo docker network inspect fullhouse-backend
ip -br addr
~~~

Record the Linux bridge interface corresponding to this Docker network. Verify the gateway is present before PostgreSQL binds to it. Do not change the subnet without coordinating service configuration and receiver constraints.

## 5. Native PostgreSQL 18

Use [PostgreSQL's Ubuntu installation instructions](https://www.postgresql.org/download/linux/ubuntu/). Install the version explicitly, not an unversioned meta-package which could choose a different major version. If Ubuntu's repository does not provide 18, configure the official PGDG repository with its documented helper:

~~~bash
sudo apt install postgresql-common
sudo /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh
sudo apt update
sudo apt install postgresql-18 postgresql-client-18
pg_lsclusters
sudo -u postgres psql -X -c 'SHOW server_version;'
~~~

If Ubuntu already supplies PostgreSQL 18, the PGDG setup is unnecessary. Verify the actual cluster name and paths (below assumes 18/main). Do not create a second cluster or overwrite an existing one inadvertently.

~~~bash
sudo -u postgres psql -X -c 'SHOW config_file;' -c 'SHOW hba_file;' -c 'SHOW ssl;' -c 'SHOW ssl_cert_file;' -c 'SHOW ssl_key_file;'
~~~

In postgresql.conf (or a reviewed included config), set:

~~~ini
listen_addresses = 'localhost,172.30.240.1'
ssl = on
password_encryption = 'scram-sha-256'
~~~

Check that the configured server cert/key exist, are valid and readable by PostgreSQL with restricted key permissions. Ubuntu's default local certificate may be sufficient for the current require policy but does not authenticate the server to clients. Plan CA/verify-full as a separate reviewed change because the receiver currently supports require; do not claim mutual or verified TLS. Never set listen_addresses='*'.

In pg_hba.conf, retain local peer admin access and narrow existing defaults. Place these rules before any broader matching rules; remove inappropriate broad network rules:

~~~text
hostssl fullhouse_auth    fullhouse_auth    172.30.240.0/24 scram-sha-256
hostssl fullhouse_billing fullhouse_billing 172.30.240.0/24 scram-sha-256
host    all               all              172.30.240.0/24 reject
~~~

Add a UFW allow rule limited to the actual bridge interface, source subnet, gateway destination and TCP 5432 (replace BRIDGE_IF):

~~~bash
sudo ufw allow in on BRIDGE_IF from 172.30.240.0/24 to 172.30.240.1 port 5432 proto tcp
~~~

Ensure PostgreSQL starts after Docker creates the bridge following reboot. On a dedicated host using 18/main, use sudo systemctl edit postgresql@18-main.service and add:

~~~ini
[Unit]
Requires=docker.service
After=docker.service
~~~

If other workloads share the cluster, review the dependency implications first. Restart and inspect the actual listener and parsed HBA:

~~~bash
sudo systemctl daemon-reload
sudo systemctl restart postgresql@18-main
sudo -u postgres psql -X -c 'SHOW listen_addresses;' -c 'SHOW ssl;' -c 'SELECT line_number,type,database,user_name,address,auth_method,error FROM pg_hba_file_rules;'
sudo ss -lntp | grep ':5432'
~~~

Create each role and database exactly once. Generate independent random passwords (openssl rand -hex 32) in a trusted context and store in a password manager. In sudo -u postgres psql -X:

~~~sql
CREATE ROLE fullhouse_auth LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION;
\password fullhouse_auth
CREATE DATABASE fullhouse_auth OWNER fullhouse_auth;
REVOKE ALL ON DATABASE fullhouse_auth FROM PUBLIC;
CREATE ROLE fullhouse_billing LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION;
\password fullhouse_billing
CREATE DATABASE fullhouse_billing OWNER fullhouse_billing;
REVOKE ALL ON DATABASE fullhouse_billing FROM PUBLIC;
\q
~~~

Do not put passwords in SQL command arguments, shell history or Git. For replacements restore reviewed backups and roles rather than run fresh initialization without checking state.

**Gate:** test from a disposable client on fullhouse-backend with a reviewed PostgreSQL 18 client image, interactive password prompt, sslmode=require and each role/database combination. Example (the current release includes postgres 18.7 client; verify the exact reviewed image/digest before pulling for this separate operator test):

~~~bash
sudo docker run --rm -it --network fullhouse-backend postgres:18.7 psql 'host=172.30.240.1 port=5432 dbname=fullhouse_auth user=fullhouse_auth sslmode=require' -W -c 'SELECT current_user, current_database(), ssl FROM pg_stat_ssl WHERE pid=pg_backend_pid();'
~~~

Repeat for Billing. Cross-database access must fail, non-TLS connections must fail, and public access must fail. Reboot and repeat network/listener checks before deploying. These checks are not a substitute for full restore rehearsal.

## 6. Cloudflare Tunnel and ingress

Use the existing Cloudflare zone for full-house.dev. In Zero Trust, find company-tunnel and determine whether it is remotely or locally managed; do not create duplicate DNS records or leave old and new connectors serving different databases. For a new or remotely managed tunnel, use [Cloudflare's setup guide](https://developers.cloudflare.com/tunnel/get-started/) and install cloudflared from its official signed package repository (or the dashboard's supported Ubuntu package instructions). Confirm the package and version.

For a remotely managed tunnel, retrieve the token through the dashboard on a trusted computer. Store it in a root-only file using sudoedit, not shell history:

~~~bash
sudo install -d -o root -g root -m 0700 /etc/cloudflared
sudo install -o root -g root -m 0600 /dev/null /etc/cloudflared/tunnel.token
sudoedit /etc/cloudflared/tunnel.token
command -v cloudflared
~~~

The install command initializes an empty file; do not rerun it on a configured host. Use a single root-owned systemd service. If a vendor-generated cloudflared service already exists, inspect and deliberately adapt it rather than create a second one. Example for a fresh remotely managed connector at /usr/bin/cloudflared (confirm the binary path and token-file support first):

~~~ini
# /etc/systemd/system/cloudflared.service
[Unit]
Description=Full House Cloudflare Tunnel
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
ExecStart=/usr/bin/cloudflared tunnel --no-autoupdate run --token-file /etc/cloudflared/tunnel.token
Restart=on-failure
RestartSec=5s

[Install]
WantedBy=multi-user.target
~~~

~~~bash
sudo systemctl daemon-reload
sudo systemctl enable --now cloudflared
sudo systemctl status cloudflared --no-pager
~~~

See [token-file documentation](https://developers.cloudflare.com/tunnel/reference/run-parameters/). For a locally managed tunnel, use the existing credentials JSON and ingress config, following [Cloudflare's local tunnel service guide](https://developers.cloudflare.com/tunnel/features/locally-managed-tunnels/as-a-service/linux/); do not convert modes implicitly. Protect/rotate credentials on a lost host. Outbound tunnel connectivity (including TCP/UDP 7844 as applicable) must work.

Configure public hostnames:

| Hostname | Origin |
| --- | --- |
| auth.full-house.dev | http://127.0.0.1:8082 |
| billing.full-house.dev | http://127.0.0.1:8083 |
| Existing APT hostname (confirm from package docs) | http://127.0.0.1:8081 |

Do not point canonical DNS at an unprotected origin. Protect Auth /admin and /admin/* with Cloudflare Access (authorized operator identities and MFA) or a separately reviewed administrative ingress. Check path matching, including encoded paths, trailing slashes and browser access to required resources. Leave normal OIDC discovery, login, account console and Billing's Stripe webhook reachable without interactive Access challenges. Ensure forwarding supplies canonical HTTPS scheme/host/port and does not trust attacker-supplied forwarded headers. Determine the actual source address seen by Keycloak; configure only that address in PROXY_TRUSTED_ADDRESSES. Check public access from outside the VPS, including anonymous denial for admin. A tunnel can be healthy while origins are absent; 502 before startup is not a successful application test.

## 7. Backup and recovery foundation

Deployment receivers create pre-change backups; those do not replace scheduled, encrypted, off-host backups. Backups contain Auth credentials, signing keys and Billing account records. Keep private decryption keys off the VPS, use a dedicated backup recipient, and choose an approved European storage location, access policy, retention and recovery objectives. OVH snapshots are supplementary and not independently proven database backups.

Example initial automated local encrypted dump mechanism (operator-selected baseline, not existing repository automation). On a trusted workstation generate an age key using age-keygen -o fullhouse-backup-key.txt and store that private key offline securely; install only the public age1... recipient on the VPS at /etc/fullhouse/backup-recipient, root-owned. Provision directories:

~~~bash
sudo install -d -m 0700 -o root -g root /etc/fullhouse /var/backups/fullhouse
sudoedit /etc/fullhouse/backup-recipient
sudo chmod 0600 /etc/fullhouse/backup-recipient
~~~

Install the following as /usr/local/sbin/fullhouse-db-backup, root-owned 0750. It uses local peer authentication, PostgreSQL 18 tools and only encrypted output on persistent storage; test on the actual host.

~~~bash
#!/usr/bin/env bash
set -euo pipefail
umask 077
dest=/var/backups/fullhouse
recipient=$(cat /etc/fullhouse/backup-recipient)
stamp=$(date -u +%Y%m%dT%H%M%SZ)
exec 9>/run/fullhouse-db-backup.lock
flock -n 9
tmp=$(mktemp -d "$dest/.partial.XXXXXX")
trap 'rm -rf -- "$tmp"' EXIT
for db in fullhouse_auth fullhouse_billing; do
    runuser -u postgres -- /usr/lib/postgresql/18/bin/pg_dump -Fc "$db" | age -r "$recipient" -o "$tmp/$db.dump.age"
done
runuser -u postgres -- /usr/lib/postgresql/18/bin/pg_dumpall --globals-only | age -r "$recipient" -o "$tmp/globals.sql.age"
mv -- "$tmp" "$dest/$stamp"
trap - EXIT
~~~

Install a root-owned /etc/systemd/system/fullhouse-db-backup.service:

~~~ini
[Unit]
Description=Encrypted Full House PostgreSQL backups
After=postgresql@18-main.service
Requires=postgresql@18-main.service

[Service]
Type=oneshot
ExecStart=/usr/local/sbin/fullhouse-db-backup
~~~

And /etc/systemd/system/fullhouse-db-backup.timer:

~~~ini
[Unit]
Description=Daily Full House database backup

[Timer]
OnCalendar=*-*-* 02:00:00 UTC
Persistent=true

[Install]
WantedBy=timers.target
~~~

~~~bash
sudo systemctl daemon-reload
sudo systemctl start fullhouse-db-backup.service
sudo systemctl enable --now fullhouse-db-backup.timer
sudo systemctl list-timers fullhouse-db-backup.timer
sudo journalctl -u fullhouse-db-backup.service --no-pager
sudo ls -l /var/backups/fullhouse
~~~

Set up an independently authenticated off-host transfer on each successful backup, with restricted upload or pull credentials, retention/immutability and alerts for stale/missing backups. The destination is intentionally not hardcoded: no approved backup provider or credentials have been supplied. Until configured and verified, the above timer is **local only**, not disaster recovery. Do not prune local or receiver backups until off-host integrity and retention are confirmed; monitor disk capacity and backup failure. Back up separately the operator inventory, runtime secrets, tunnel and release configuration through an approved encrypted secret backup process; preserve the independently trusted signing public keys and approved releases.

On a disposable isolated PostgreSQL 18 instance, decrypt each archive with the offline key, inspect pg_restore --list, restore into a fresh test database with appropriate test roles, and use pg_restore --exit-on-error (or reviewed role/ownership remapping). Inspect globals SQL before applying it; never replay cluster-wide globals blindly into an existing cluster. Verify Auth accounts/realm keys and Billing migration history, subscriptions and event IDs with application-level tests. Record restore duration and latest successful recovery point; destroy test secrets/data securely afterwards. Do not restore production databases into an internet-exposed rehearsal environment.

## 8. Prepare release branches and restricted host receivers

Read [service-deployment.md](service-deployment.md) for the trust model, exact signing protocol, receiver validation and failure handling. Confirm both service repositories' reviewed main contains release/deploy workflows and an eligible annotated version tag generated by green main CI. If main is still a template, open and review develop-to-main promotion PRs first. No direct develop deployment. Auth and Billing may pin different immutable CommonWork commits; do not assume the latest main helper is compatible. Inspect both release.yml and deploy.yml in each reviewed service revision and require consistent pins within that service. Rehearse the exact installed helper and service release.

**Workstation** with .NET 10: clone CommonWork and the service repos in a trusted workspace. For each service, check out its reviewed CommonWork pin, then build:

~~~bash
git checkout --detach REVIEWED_COMMONWORK_SHA
dotnet publish tools/Deployment/Deployment.csproj -c Release -r linux-x64 --self-contained true -o artifacts/deployment-helper
install -m 0755 deploy/receive.sh artifacts/deployment-helper/receive.sh
~~~

Use a clean output directory for each build; transfer the entire published directory (including profiles) and the service's own deploy/receive.sh wrapper from reviewed main through the personal SSH channel. Generate/verify checksums on the workstation and VPS before install. For example, package the helper with tar, checksum the archive, transfer both, verify against the workstation digest, extract as the personal user to a private temp directory. Inspect the contents before installing root-owned, nonwritable by nonroot, under /usr/local/libexec/fullhouse-auth-deployment or /usr/local/libexec/fullhouse-billing-deployment. Preserve executable modes for FullHouse.Deployment and receive.sh. Install the consumer wrapper separately as /usr/local/sbin/fullhouse-auth-deploy or /usr/local/sbin/fullhouse-billing-deploy with root:root 0755. Do not install a privileged helper from a release archive.

Example VPS initial install after verified extraction (repeat with svc=billing and its own matching helper/wrapper):

~~~bash
svc=auth
sudo install -d -o root -g root -m 0700 "/srv/fullhouse/$svc"
sudo install -d -o root -g root -m 0755 "/usr/local/libexec/fullhouse-$svc-deployment"
sudo cp -a VERIFIED_HELPER_DIRECTORY/. "/usr/local/libexec/fullhouse-$svc-deployment/"
sudo chown -R root:root "/usr/local/libexec/fullhouse-$svc-deployment"
sudo chmod -R go-w "/usr/local/libexec/fullhouse-$svc-deployment"
sudo chmod 0755 "/usr/local/libexec/fullhouse-$svc-deployment/FullHouse.Deployment" "/usr/local/libexec/fullhouse-$svc-deployment/receive.sh"
sudo install -o root -g root -m 0755 VERIFIED_SERVICE_WRAPPER "/usr/local/sbin/fullhouse-$svc-deploy"
~~~

For upgrades, disable deployments first, ensure no receiver is active, retain the old installation and replace the whole directory from a clean build instead of overlaying stale files.

Create dedicated service SSH accounts without Docker membership or general sudo. A forced command requires a functional shell; do not set nologin for these accounts. Use a locked password and root-controlled authorized_keys (verify effective SSH policy and actual key login on Ubuntu):

~~~bash
for svc in auth billing; do
    account="fullhouse-$svc-deploy"
    sudo useradd -m -s /bin/bash "$account"
    sudo passwd -l "$account"
    sudo chown root:root "/home/$account"
    sudo chmod 0755 "/home/$account"
    sudo install -d -o root -g root -m 0755 "/home/$account/.ssh"
    sudo install -o root -g root -m 0644 /dev/null "/home/$account/.ssh/authorized_keys"
done
~~~

These commands are first-time only; do not truncate existing authorized_keys on repeat. On the workstation generate separate noninteractive CI keys, stored securely:

~~~bash
umask 077
ssh-keygen -t ed25519 -N '' -f auth-deploy
ssh-keygen -t ed25519 -N '' -f billing-deploy
~~~

On the VPS, edit each respective authorized_keys with sudoedit. One line each (replace public key placeholder with the complete matching public key):

~~~text
restrict,command="sudo -n /usr/local/sbin/fullhouse-auth-deploy" ssh-ed25519 AUTH_PUBLIC_KEY
~~~

~~~text
restrict,command="sudo -n /usr/local/sbin/fullhouse-billing-deploy" ssh-ed25519 BILLING_PUBLIC_KEY
~~~

Use sudo visudo -f /etc/sudoers.d/fullhouse-deployment to add:

~~~sudoers
fullhouse-auth-deploy ALL=(root) NOPASSWD: /usr/local/sbin/fullhouse-auth-deploy ""
Defaults!/usr/local/sbin/fullhouse-auth-deploy env_keep += "SSH_ORIGINAL_COMMAND"
fullhouse-billing-deploy ALL=(root) NOPASSWD: /usr/local/sbin/fullhouse-billing-deploy ""
Defaults!/usr/local/sbin/fullhouse-billing-deploy env_keep += "SSH_ORIGINAL_COMMAND"
~~~

~~~bash
sudo visudo -c
sudo -l -U fullhouse-auth-deploy
sudo -l -U fullhouse-billing-deploy
id fullhouse-auth-deploy
id fullhouse-billing-deploy
namei -l /home/fullhouse-auth-deploy/.ssh/authorized_keys
namei -l /home/fullhouse-billing-deploy/.ssh/authorized_keys
~~~

**Gate:** From workstation use each dedicated key and pinned known_hosts file with StrictHostKeyChecking=yes; requests for id, an interactive shell and port forwarding must be rejected by receiver/SSH and not execute. Test cross-service keys and arbitrary sudo commands are denied; rehearse a valid signed bundle on a disposable host before production. Do not stream a real release until ready. Rootful Docker/approved release images remain privileged; receiver checks are not full sandboxing.

## 9. GitHub environments and release signing

For each service create separate signing keys on the trusted workstation:

~~~bash
umask 077
for svc in auth billing; do
    openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$svc-signing.pem"
    openssl pkey -in "$svc-signing.pem" -pubout -out "$svc-signing.pub.pem"
done
~~~

Private signing PEM belongs only in the protected release environment (and approved secure recovery custody); never transfer it to the VPS or commit it. Install the independently verified public PEM on the VPS at /srv/fullhouse/auth/release-signing.pub.pem and /srv/fullhouse/billing/release-signing.pub.pem, root:root 0600.

Open Settings -> Environments in each service repository and configure:

| Environment | Type | Name | Value |
| --- | --- | --- | --- |
| release | secret | RELEASE_SIGNING_PRIVATE_KEY | Matching private RSA PEM |
| production | secret | DEPLOY_SSH_KEY | Matching CI private SSH key |
| production | secret | DEPLOY_KNOWN_HOSTS | Independently verified server host key in known_hosts format |
| production | variable | DEPLOY_SSH_HOST | Direct reachable VPS hostname/IP (not tunnel URL) |
| production | variable | DEPLOY_SSH_PORT | Actual port, usually 22 |
| production | variable | DEPLOY_ENABLED | false until acceptance |
| production | variable | RELEASE_SIGNING_PUBLIC_KEY | Matching public RSA PEM |

Require trusted reviewers on both environments, restrict execution to main, prevent self-review where available, and confirm the GitHub plan supports these protections. Do not silently weaken controls if unsupported. Verify the host key from provider console, construct known_hosts for the exact SSH host and port (nonstandard port uses [host]:port), and test independently. Never accept a deployment-time ssh-keyscan without out-of-band verification.

## 10. APT service

Port 8081 is reserved by the Auth and Billing contracts. Preserve the established APT hostname, signing keys, package repository data, client trust and existing publication/deployment procedure. APT is not a dependency for deploying the self-contained Auth/Billing receivers. No verified APT repository or installation guide was available while writing this runbook; do not invent a new service, domain or regenerate signing keys. Restore or configure the APT origin only after locating the authoritative APT runbook; verify signed metadata and an apt update from a disposable client. This may be completed separately.

## 11. Auth production configuration

Create the files with sudo install -o root -g root -m 0600 /dev/null PATH on a fresh host only, then sudoedit PATH. Never truncate existing files. Confirm root ownership and permissions.

File /srv/fullhouse/auth/database.env: exactly six unquoted entries:

~~~dotenv
PGHOST=172.30.240.1
PGPORT=5432
PGDATABASE=fullhouse_auth
PGUSER=fullhouse_auth
PGPASSWORD=REPLACE_WITH_ACTUAL_32_OR_MORE_HEX_PASSWORD
PGSSLMODE=require
~~~

File /srv/fullhouse/auth/runtime.env:

~~~dotenv
AUTH_PORT=8082
AUTH_DB_NETWORK=fullhouse-backend
AUTH_ORIGIN=https://auth.full-house.dev
PROXY_TRUSTED_ADDRESSES=REPLACE_WITH_VERIFIED_PROXY_ADDRESS_OR_CIDR
WEB_CLIENT_SECRET=REPLACE_WITH_UNIQUE_RANDOM_SECRET
WEB_REDIRECT_URI=REPLACE_WITH_APPROVED_HTTPS_CALLBACK
WEB_LOGOUT_URI=REPLACE_WITH_APPROVED_HTTPS_LOGOUT_CALLBACK
WEB_ORIGIN=REPLACE_WITH_APPROVED_HTTPS_ORIGIN
PUBLIC_REDIRECT_URI=REPLACE_WITH_APPROVED_CALLBACK
PUBLIC_LOGOUT_URI=REPLACE_WITH_APPROVED_LOGOUT_CALLBACK
PUBLIC_ORIGIN=REPLACE_WITH_APPROVED_ORIGIN
SMTP_HOST=REPLACE_WITH_PROVIDER
SMTP_PORT=587
SMTP_FROM=REPLACE_WITH_VERIFIED_SENDER
SMTP_USER=REPLACE_WITH_PROVIDER_USER
SMTP_PASSWORD=REPLACE_WITH_PROVIDER_SECRET
~~~

Check the actual reviewed production Compose and realm template before use. No wildcards, local development values or fictitious production callback domains. Native callbacks must be platform registered. Do not include POSTGRES_PASSWORD or KC_DB_URL/KC_DB_USERNAME/KC_DB_PASSWORD; the receiver derives runtime DB configuration. Do not include bootstrap credentials in runtime.env. Configure SMTP with authenticated STARTTLS; provider selection and real callbacks remain operator inputs.

First deployment only, /srv/fullhouse/auth/bootstrap.env:

~~~dotenv
KC_BOOTSTRAP_ADMIN_USERNAME=bootstrap-admin
KC_BOOTSTRAP_ADMIN_PASSWORD=REPLACE_WITH_UNIQUE_RANDOM_SECRET
~~~

Never use this bootstrap file to recover an existing realm. For existing realm changes use reviewed migrations/admin configuration, not re-import or realm deletion.

## 12. Publish and deploy Auth

Read Auth's controlled deployment guide, not its legacy local/manual Compose examples. Review CI, exact tag, image security and disposable rehearsal results. With DEPLOY_ENABLED=false, dispatch **Publish selected release** on main, tag=actual annotated vMAJOR.MINOR.PATCH, dry_run=true, service_only=true (unless deliberately publishing eligible SDK packages). Review the results and complete the acceptance gates in the shared guide. Dispatch again with dry_run=false, approve the protected release and confirm the signed artifacts exist. Do not overwrite immutable releases.

Only after operator provisioning review, backup restoration and applicable rehearsal evidence: set DEPLOY_ENABLED=true in production, dispatch **Deploy published service** on main with the published tag and target=production, approve. The receiver manages image loading, database backup, startup and health checks. Do not manually pull, build or migrate in parallel. On a failed or timed-out deployment inspect host state and RECOVERY_REQUIRED before retry.

~~~bash
curl -fsS https://auth.full-house.dev/realms/fullhouse/.well-known/openid-configuration | jq '{issuer,jwks_uri,authorization_endpoint,token_endpoint}'
sudo docker ps
~~~

Issuer must be exactly https://auth.full-house.dev/realms/fullhouse. Verify the trusted proxy source and HTTPS redirects, and anonymous admin denial. Using the secured admin console, create a named administrator with MFA, test a new login, delete the bootstrap account, remove bootstrap.env and recreate Keycloak without the bootstrap override using the reviewed deployed Compose/receiver procedure. Inspect the effective environment without dumping secrets. If the exact supported recreation procedure is unclear, stop and review the receiver; do not run local compose commands against production. Test email connection and actual email verification/reset delivery before enabling public registration. Test standard code+PKCE login, logout, SSO and persistence across restart; keep registration disabled until acceptance.

## 13. Billing sandbox configuration and deployment

Create /srv/fullhouse/billing/database.env in the same manner as Auth with database/user fullhouse_billing and its own independent password. Use the same six keys, host, port and TLS mode. Remove ConnectionStrings__Billing from runtime.env.

In Stripe sandbox create a fixed recurring price per product/plan; configure the hosted portal for payment-method management and end-of-period cancellation only. Register HTTPS webhook https://billing.full-house.dev/v1/webhooks/stripe and obtain the endpoint-specific signing secret. Configure checkout.session.completed, checkout.session.async_payment_succeeded, checkout.session.async_payment_failed, applicable customer.subscription and invoice events listed in the reviewed Billing README. Check the compatible API version. No live keys, real payments, arbitrary client-provided return URLs or wildcard clients.

Create an approved distinct OIDC client for the first application. Exact issuer, audience fullhouse-billing, requested billing.read/billing.write as appropriate, exact client ID and callback allowlist; use access tokens, not ID tokens. Public clients have no secret, use PKCE S256 and must not be granted unnecessary write scope. Follow Auth's consumer contract.

File /srv/fullhouse/billing/runtime.env (example one product; use real approved values):

~~~dotenv
BILLING_PORT=8083
BILLING_DB_NETWORK=fullhouse-backend
Billing__Issuer=https://auth.full-house.dev/realms/fullhouse
Billing__Audience=fullhouse-billing
Billing__AllowLocalHttpIssuer=false
Billing__ReadScopes__0=billing.read
Billing__WriteScopes__0=billing.write
Billing__StripeSecretKey=sk_test_REPLACE_ME
Billing__WebhookSecret=whsec_REPLACE_ME
Billing__Products__0__Id=product-a
Billing__Products__0__Name=Product A
Billing__Products__0__Clients__0=app-a
Billing__Products__0__SuccessUrl=REPLACE_WITH_APPROVED_HTTPS_URL
Billing__Products__0__CancelUrl=REPLACE_WITH_APPROVED_HTTPS_URL
Billing__Products__0__PortalReturnUrl=REPLACE_WITH_APPROVED_HTTPS_URL
Billing__Products__0__Plans__0__Id=monthly
Billing__Products__0__Plans__0__Name=Monthly
Billing__Products__0__Plans__0__PriceId=price_REPLACE_ME
~~~

Use the reviewed .env.example as reference, not a production file to copy verbatim. Confirm all placeholder values are replaced and no secrets printed. Repeat Auth's publish dry run, actual signed publication, enablement and protected deployment for Billing. Its receiver coordinates quiescence, backup, selected-image EF migration and migration-aware readiness. Never manually run parallel migrations.

~~~bash
curl -fsS https://billing.full-house.dev/health
sudo docker ps
~~~

## 14. Acceptance record and operations

For each item retain dated, redacted evidence in an operator acceptance record. Never attach tokens or unredacted dumps.

- OS updates, reboot, personal SSH/sudo, denied password/root access, denied arbitrary CI commands, host key and firewall checked externally over applicable IP families.
- Docker network and loopback binds verified, PostgreSQL TLS and cross-database denial tested, no public database or management port.
- Cloudflare canonical HTTPS, admin route restrictions, public discovery and webhook reachability verified.
- Backup timer, off-host transfer, alerting, retention and isolated restore tested; disk/RAM monitoring configured.
- Actual signed release dry run and disposable receiver rehearsal; invalid signature, interrupted transfer, unsafe configuration, failed migration/readiness and recovery handling reviewed/tested as applicable.
- Auth named admin/MFA, removed bootstrap, SMTP/verification/recovery, OIDC audience/scope, logout, SSO and restart persistence checked.
- Billing: no token/invalid issuer/audience -> 401; insufficient scope or forbidden product -> 403; no payment -> no entitlement; successful sandbox subscription -> grant; duplicate checkout/webhook -> no duplicate; cancellation retains only paid-through coverage; failed renewal or expired coverage -> deny; Stripe unavailable -> fail closed; restart preserves state.
- Consumer backend validates access token and asks Billing for fresh entitlement before protected access. Do not treat redirect or UI state as authorization.
- Confirm live payments remain disabled; sandbox acceptance is not live-payment authorization.

Review available disk, docker image usage, journal and service status regularly. Do not run indiscriminate docker system prune or delete receiver backups/previous releases. Plan patching of Ubuntu, Docker, PostgreSQL, cloudflared and reviewed image pins; rehearse upgrades and document downtime. Use external uptime monitoring with no credentials in URL. Alert on database/tunnel/service failures, failed or missing backups and capacity thresholds.

## 15. Disaster recovery and replacement

1. Disable GitHub production promotion for both services and prevent traffic from reaching the old origin. Preserve forensic evidence if compromise is suspected.
2. Determine last trusted release, backup and configuration. Revoke lost VPS SSH/deploy credentials and tunnel token as appropriate; rotate secrets based on exposure. A VPS loss must not silently change the Auth issuer.
3. Rebuild host using sections 1–9. Restore role/database and host-secret configuration through the approved isolated restoration process. Restore Auth realm signing keys, users, clients and exact issuer; restore Billing data, migration history and processed-event state. Verify backups and state before routing traffic.
4. The first-deployment receiver may refuse a nonempty schema when no current release state exists. Preserve/restore the trusted deployment metadata and compatible tooling, or follow a separately reviewed recovery/bootstrap procedure. Do not fabricate a current pointer, clear RECOVERY_REQUIRED blindly, or wipe a database to satisfy the receiver.
5. Restore the exact verified application release and compatible database schema, validate isolated before public cutover, then route the canonical hostnames to the replacement. Check Stripe sandbox reconciliation and webhook retries, Auth tokens and consumer access. Record downtime and recovery point.
6. Re-enable promotion only after operator reconciliation, verified health, and all acceptance evidence. A container rollback does not reverse DB migrations. When RECOVERY_REQUIRED exists, inspect state, restore or forward-fix, reconcile current release and only then clear the marker according to the shared receiver recovery contract.

## 16. Explicit open decisions

This runbook specifies a proposed fresh-host baseline; commands have not been executed against an OVH VPS in this documentation change. Confirm the actual Ubuntu version, VPS capacity, provider tunnel management mode, SMTP provider, client URLs, backup target/retention/recovery objectives, APT runbook and actual service release tags. The example daily backup schedule, personal username, UTC and root-owned token-file service are operator defaults, not established product requirements. The current supported PostgreSQL require TLS mode encrypts without verifying server identity. Review these decisions before production. Neither this document nor a green CI run proves real host readiness.

See also [OVHcloud VPS documentation](https://help.ovhcloud.com/), [Ubuntu OpenSSH](https://documentation.ubuntu.com/server/how-to/security/openssh-server/), [Docker firewall behavior](https://docs.docker.com/engine/network/packet-filtering-firewalls/), and [PostgreSQL 18 client authentication](https://www.postgresql.org/docs/18/client-authentication.html).
