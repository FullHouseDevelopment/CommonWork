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
| Billing | billing.full-house.dev -> Nginx allowlist 127.0.0.1:8088 -> 127.0.0.1:8083 -> container 8080 |
| Database | Native PostgreSQL 18, separate databases and logins |
| Docker | Rootful Engine, Compose >= 2.24.4; fullhouse-backend, 172.30.240.0/24, gateway 172.30.240.1 |
| Release | Reviewed main, annotated tag, signed immutable image bundle, protected GitHub environments |

Record actual OS, region, IPv4/IPv6, SSH port, host key fingerprint, tunnel ID, storage, backup location, release tags and CommonWork pins in an operator inventory (no secrets). Check RAM and disk for concurrent service operation, image staging, backup, restoration and upgrades. No fixed resource sizing has been load-tested here. Keep the OVH console/rescue access available throughout.

If replacing an existing server, decide which data is authoritative and fence the old host before routing real traffic. Never initialize an empty realm as a substitute for restoring a live realm. A replacement that loses realm signing keys or subjects is an identity migration, not an ordinary redeployment.

## 2. First OVH login and personal account

### 2.1 OVH and workstation

In OVHcloud Manager select Bare Metal Cloud → VPS → your new VPS. Verify the European region, image (the previous server used Ubuntu 26.04.1 LTS), public IPv4, initial username and authentication method. Locate the KVM/console and rescue controls before changing SSH. Reinstall only if you intend to destroy the existing data. On your Ubuntu workstation:

~~~bash
sudo apt update
sudo apt install openssh-client git curl jq openssl age
install -d -m 0700 ~/.ssh
~~~

Use the OVH initial password or matching private key as applicable. If the server expects a particular key, use ssh -i PATH_TO_KEY; do not copy private keys to the server. Verify the host fingerprint through the provider console before accepting it. If reusing an IP, inspect the old known_hosts entry using ssh-keygen -F VPS_IP; remove it with ssh-keygen -R VPS_IP only after independently confirming the replacement host fingerprint.

### 2.2 Create personal access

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

Confirm root via sudo. On the workstation run nano ~/.ssh/config (preserve any existing entries) and chmod 600 ~/.ssh/config. Add this entry:

~~~sshconfig
Host fullhouse-vps
    HostName VPS_IP
    User yaref92
    IdentityFile ~/.ssh/fullhouse-vps-admin
    IdentitiesOnly yes
~~~

Test the alias with ssh fullhouse-vps in a new terminal. From now on use the personal account for VPS commands; keep the original session open until hardening is verified.

## 3. Patch and harden Ubuntu

### 3.1 Hostname and system baseline

Choose an internal hostname, for example fullhouse-services-01 (not the public Auth issuer):

~~~bash
hostnamectl
sudo hostnamectl set-hostname fullhouse-services-01
sudoedit /etc/hosts
~~~

If the 127.0.1.1 entry references the old hostname, change that entry to the selected name; retain localhost and other mappings. Check getent hosts "$(hostname)" and sudo -v. If cloud-init overrides the hostname at reboot, add preserve_hostname: true in /etc/cloud/cloud.cfg.d/99-fullhouse-hostname.cfg and verify after reboot. Inspect free -h, swapon --show and df -h; review capacity before adding swap or running concurrent services. The former 4 GB host had no swap; do not assume identical new-host sizing.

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

Explicitly disable unattended automatic reboot, as in the previous VPS hardening policy:

~~~bash
printf 'Unattended-Upgrade::Automatic-Reboot "false";\n' | sudo tee /etc/apt/apt.conf.d/52fullhouse-unattended-upgrades >/dev/null
sudo systemctl enable --now apt-daily.timer apt-daily-upgrade.timer
apt-config dump | grep -i 'Unattended-Upgrade::Automatic-Reboot'
test ! -e /var/run/reboot-required || cat /var/run/reboot-required
~~~

When required run sudo reboot only after verifying the personal login and console; reconnect with ssh fullhouse-vps. Review third-party updates separately.

### 3.2 SSH and provider account retirement

Inspect the effective configuration and existing rules:

~~~bash
sudo grep -nE '^[[:space:]]*Include[[:space:]]' /etc/ssh/sshd_config
sudo grep -nE '^[[:space:]]*(AllowUsers|AllowGroups|Match|PasswordAuthentication|PermitRootLogin|AuthorizedKeysFile)' /etc/ssh/sshd_config /etc/ssh/sshd_config.d/*.conf
~~~

If absent, add Include /etc/ssh/sshd_config.d/*.conf near the beginning of the global sshd_config before any Match blocks using sudoedit. Review existing allowlists and Match blocks. Run sudoedit /etc/ssh/sshd_config.d/00-fullhouse-hardening.conf and enter:

~~~sshconfig
PermitRootLogin no
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitEmptyPasswords no
AllowUsers yaref92
~~~

OpenSSH uses the first obtained value for most options. Inspect other snippets and Match blocks (including cloud-init) and verify actual effective settings; do not assume the filename alone overrides them.

~~~bash
sudo sshd -t
sudo sshd -T | grep -E '^(permitrootlogin|pubkeyauthentication|passwordauthentication|kbdinteractiveauthentication|permitemptypasswords) '
sudo systemctl reload ssh
~~~

Verify a new personal login and sudo; test ssh ubuntu@VPS_IP and ssh root@VPS_IP from the workstation (both must fail). If no provider recovery workflow requires ubuntu, retire it without deleting its files:

~~~bash
id ubuntu
sudo -l -U ubuntu
sudo usermod -s /usr/sbin/nologin ubuntu
sudo passwd -l ubuntu
sudo gpasswd -d ubuntu sudo  # only if it belongs to sudo
sudo -l -U ubuntu
~~~

Inspect /etc/sudoers.d for explicit cloud-init sudo grants and use sudo visudo -f ACTUAL_FILE to remove only the retired user's grant. Move its authorized_keys into root-only recovery storage if present and not required by provider recovery. Run sudo visudo -c. Do not close the original session until a second personal login is proven. Password locking alone does not revoke SSH key access. Later explicitly extend AllowUsers for the restricted deployment accounts in sections 8 and 10.

### Firewall

Confirm actual SSH port and IPv6 policy before enabling UFW. GitHub-hosted runners need direct SSH for the present deployment transport; do not restrict SSH to your home IP alone unless an approved runner/network design replaces it. Prefer key-only authentication and provider edge filtering where compatible. No public 80, 443, 5432, 8081–8083, 8088 or 9000 is needed for tunnel-based origin traffic.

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

The previous VPS used Ubuntu's native packages. Prefer this path if it supplies a supported Engine and Compose >= 2.24.4:

~~~bash
sudo apt update
apt-cache policy docker.io docker-compose-v2
sudo apt install docker.io docker-compose-v2
sudo systemctl enable --now docker
sudo docker version
sudo docker compose version
sudo docker run --rm hello-world
~~~

If successful and versions meet requirements, skip the alternative block. Otherwise use the [official Ubuntu Docker Engine instructions](https://docs.docker.com/engine/install/ubuntu/), reviewing conflicting package removal and release support. Do not mix the two package distributions. Alternative fresh-host path:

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

Identify the actual Linux bridge:

~~~bash
NET_ID=$(sudo docker network inspect -f '{{.Id}}' fullhouse-backend)
BRIDGE_IF=$(sudo docker network inspect -f '{{index .Options "com.docker.network.bridge.name"}}' fullhouse-backend)
if [ -z "$BRIDGE_IF" ] || [ "$BRIDGE_IF" = '<no value>' ]; then
    BRIDGE_IF="br-${NET_ID:0:12}"
fi
printf '%s\n' "$BRIDGE_IF"
ip -4 addr show dev "$BRIDGE_IF"
~~~

Record the interface for section 5 and recompute it if a new shell is opened. Verify the gateway is present before PostgreSQL binds to it. Do not change the subnet without coordinating service configuration and receiver constraints.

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

For the standard 18/main cluster (adjust to the paths reported by SHOW), back up and edit the files explicitly:

~~~bash
sudo install -d -m 0700 /root/fullhouse-config-backup
sudo cp -a /etc/postgresql/18/main/postgresql.conf /etc/postgresql/18/main/pg_hba.conf /root/fullhouse-config-backup/
sudoedit /etc/postgresql/18/main/postgresql.conf
~~~

Replace existing active values rather than duplicating them. Set:

~~~ini
listen_addresses = 'localhost,172.30.240.1'
ssl = on
password_encryption = 'scram-sha-256'
~~~

Check that the configured server cert/key exist, are valid and readable by PostgreSQL with restricted key permissions. Ubuntu's default local certificate may be sufficient for the current require policy but does not authenticate the server to clients. Plan CA/verify-full as a separate reviewed change because the receiver currently supports require; do not claim mutual or verified TLS. Never set listen_addresses='*'.

Run sudoedit /etc/postgresql/18/main/pg_hba.conf (or the discovered path). Retain local peer admin access and narrow existing defaults. Place these rules before any broader matching rules; remove inappropriate broad network rules:

~~~text
hostssl fullhouse_auth    fullhouse_auth    172.30.240.0/24 scram-sha-256
hostssl fullhouse_billing fullhouse_billing 172.30.240.0/24 scram-sha-256
host    all               all              172.30.240.0/24 reject
~~~

Add a UFW allow rule limited to the actual bridge interface, source subnet, gateway destination and TCP 5432 (replace BRIDGE_IF):

~~~bash
sudo ufw allow in on "$BRIDGE_IF" from 172.30.240.0/24 to 172.30.240.1 port 5432 proto tcp
sudo ufw status numbered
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

Repeat the actual tests (enter the relevant password):

~~~bash
sudo docker run --rm -it --network fullhouse-backend postgres:18.7 psql 'host=172.30.240.1 port=5432 dbname=fullhouse_billing user=fullhouse_billing sslmode=require' -W -c 'SELECT current_user, current_database(), ssl FROM pg_stat_ssl WHERE pid=pg_backend_pid();'
# Expected rejection
sudo docker run --rm -it --network fullhouse-backend postgres:18.7 psql 'host=172.30.240.1 port=5432 dbname=fullhouse_billing user=fullhouse_auth sslmode=require' -W -c 'SELECT 1;'
sudo docker run --rm -it --network fullhouse-backend postgres:18.7 psql 'host=172.30.240.1 port=5432 dbname=fullhouse_auth user=fullhouse_billing sslmode=require' -W -c 'SELECT 1;'
sudo docker run --rm -it --network fullhouse-backend postgres:18.7 psql 'host=172.30.240.1 port=5432 dbname=fullhouse_auth user=fullhouse_auth sslmode=disable' -W -c 'SELECT 1;'
~~~

From workstation run nc -vz -w 5 VPS_IP 5432 (install netcat-openbsd if necessary); public access must fail. Repeat for public IPv6 if assigned. Reboot and repeat network/listener checks before deploying. These checks are not a substitute for full restore rehearsal.

## 6. Cloudflare Tunnel and ingress

The former server used company-tunnel.service, /usr/local/bin/cloudflared, and /etc/company-infrastructure/cloudflared-token. Preserve the service identity and credential location. A package installation may instead use /usr/bin/cloudflared. Do not leave two connectors serving different databases.

### 6.1 Install on VPS

Inspect command -v cloudflared and systemctl list-unit-files for existing services first. Fresh host:

~~~bash
sudo install -d -m 0755 /usr/share/keyrings
sudo curl -fsSL https://pkg.cloudflare.com/cloudflare-main.gpg -o /usr/share/keyrings/cloudflare-main.gpg
sudo chmod 0644 /usr/share/keyrings/cloudflare-main.gpg
echo 'deb [signed-by=/usr/share/keyrings/cloudflare-main.gpg] https://pkg.cloudflare.com/cloudflared any main' | sudo tee /etc/apt/sources.list.d/cloudflared.list
sudo apt update
sudo apt install cloudflared
command -v cloudflared
cloudflared --version
cloudflared tunnel run --help | grep token-file
~~~

### 6.2 Get the tunnel credential (browser)

1. Sign in to https://one.dash.cloudflare.com/ and choose the Full House account.
2. Open Networking → Tunnels (older UI: Networks → Connectors → Cloudflare Tunnels).
3. Select company-tunnel; confirm it is remotely managed. Open connector setup/add replica. If it does not exist, create a Cloudflared tunnel named company-tunnel.
4. Choose Linux/Debian, copy only the token from the installation command into the protected file below. Do not execute the token-bearing command in shell history. For a lost/compromised server rotate the token and revoke old connectors; coordinate intentional replicas.
5. If locally managed, stop this branch and recover the existing config and credentials following the [local tunnel guide](https://developers.cloudflare.com/tunnel/features/locally-managed-tunnels/as-a-service/linux/); do not implicitly change management mode.

### 6.3 Install company-tunnel.service (VPS)

~~~bash
sudo install -d -o root -g root -m 0700 /etc/company-infrastructure
sudo test -e /etc/company-infrastructure/cloudflared-token || sudo install -o root -g root -m 0600 /dev/null /etc/company-infrastructure/cloudflared-token
sudoedit /etc/company-infrastructure/cloudflared-token
getent passwd cloudflared || sudo useradd --system --user-group --no-create-home --shell /usr/sbin/nologin cloudflared
sudoedit /etc/systemd/system/company-tunnel.service
~~~

Paste the token as a single line in the first file. For the service unit enter the following (adjust ExecStart binary path to command -v output; do not create a second unit if one exists):

~~~ini
[Unit]
Description=Full House company tunnel
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
User=cloudflared
Group=cloudflared
LoadCredential=cloudflared-token:/etc/company-infrastructure/cloudflared-token
ExecStart=/usr/bin/cloudflared tunnel --no-autoupdate run --token-file ${CREDENTIALS_DIRECTORY}/cloudflared-token
Restart=on-failure
RestartSec=5s
NoNewPrivileges=true
PrivateTmp=true
ProtectHome=true
ProtectSystem=strict

[Install]
WantedBy=multi-user.target
~~~

~~~bash
sudo chmod 0644 /etc/systemd/system/company-tunnel.service
sudo systemd-analyze verify /etc/systemd/system/company-tunnel.service
sudo systemctl daemon-reload
sudo systemctl enable --now company-tunnel.service
sudo systemctl status company-tunnel.service --no-pager
sudo journalctl -u company-tunnel.service -n 30 --no-pager
~~~

Verify healthy connector in dashboard; check outbound TCP/UDP 7844 if not connected. Do not share unredacted logs.

### 6.4 Add public routes (browser)

Networking → Tunnels → company-tunnel → Routes → Add route → Published application (older UI: Public hostnames). For each entry select its subdomain, full-house.dev domain, HTTP type and loopback destination, then save.

| Hostname | Origin |
| --- | --- |
| auth.full-house.dev | http://127.0.0.1:8082 |
| billing.full-house.dev | http://127.0.0.1:8088 (managed public ingress; never 8083) |
| apt.full-house.dev | http://127.0.0.1:8081 |

Before adding or changing the Billing route, install the reviewed deny-by-default ingress from
[Public ingress policy and cutover](public-ingress.md). Do not point any public route at port 8083.
For a fresh deployment use the documented boundary-only mode until Billing is running.
Verify DNS points to the intended tunnel; no old direct origin or duplicate conflicting record. 502 before origin startup is expected, not application acceptance.

### 6.5 Admin access and proxy verification

Zero Trust → Access → Applications → Add application → Self-hosted. Configure a path-scoped application for auth.full-house.dev/admin and descendants (cover /admin, /admin/ and deeper paths according to dashboard path rules). Add an Allow policy limited to named administrators or approved identity-provider group, require MFA at the IdP; deny others. Do not add catch-all bypass. Test anonymous denial, authorized admin access, encoded paths and normal OIDC /realms/ and /resources/ access. Keep Billing webhook/API free from interactive Access challenges.

Before deploying Auth, verify actual proxy source and forwarded scheme/host/port with a disposable reviewed HTTP diagnostic container attached to fullhouse-backend, bound only to 127.0.0.1:8082. Send local and tunnel requests including forged forwarded headers; inspect source and headers without logging credentials. Remove the diagnostic before starting Auth. The gateway IP is a candidate, not proof. If forwarded header trust or admin restrictions cannot be demonstrated, stop before exposing Auth. See [official package repository](https://pkg.cloudflare.com/) and [tunnel setup](https://developers.cloudflare.com/tunnel/get-started/).

## 7. Backup and recovery foundation

Deployment receivers create pre-change backups; those do not replace scheduled, encrypted, off-host backups. Backups contain Auth credentials, signing keys and Billing account records. Keep private decryption keys off the VPS, use a dedicated backup recipient, and choose an approved European storage location, access policy, retention and recovery objectives. OVH snapshots are supplementary and not independently proven database backups.

Example initial automated local encrypted dump mechanism (operator-selected baseline, not existing repository automation). On a trusted workstation generate an age key using age-keygen -o fullhouse-backup-key.txt and store that private key offline securely; install only the public age1... recipient on the VPS at /etc/fullhouse/backup-recipient, root-owned. Provision directories:

~~~bash
sudo install -d -m 0700 -o root -g root /etc/fullhouse /var/backups/fullhouse
sudoedit /etc/fullhouse/backup-recipient
sudo chmod 0600 /etc/fullhouse/backup-recipient
~~~

Run sudoedit /usr/local/sbin/fullhouse-db-backup and paste the following script, then sudo chown root:root /usr/local/sbin/fullhouse-db-backup and sudo chmod 0750 /usr/local/sbin/fullhouse-db-backup. It uses local peer authentication, PostgreSQL 18 tools and only encrypted output on persistent storage; test on the actual host.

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

Run sudoedit /etc/systemd/system/fullhouse-db-backup.service and paste:

~~~ini
[Unit]
Description=Encrypted Full House PostgreSQL backups
After=postgresql@18-main.service
Requires=postgresql@18-main.service

[Service]
Type=oneshot
ExecStart=/usr/local/sbin/fullhouse-db-backup
~~~

Run sudoedit /etc/systemd/system/fullhouse-db-backup.timer and paste:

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

Example restore drill on a trusted isolated workstation with PostgreSQL 18 client, Docker and age. Transfer only encrypted backups to this machine via your approved backup transport. Use a private directory and avoid keeping decrypted dumps at rest:

~~~bash
umask 077
BACKUP_DIR=REPLACE_WITH_ENCRYPTED_BACKUP_DIRECTORY
AGE_KEY=REPLACE_WITH_OFFLINE_KEY_PATH
age -d -i "$AGE_KEY" "$BACKUP_DIR/fullhouse_auth.dump.age" | pg_restore --list
age -d -i "$AGE_KEY" "$BACKUP_DIR/fullhouse_billing.dump.age" | pg_restore --list
~~~

Create a disposable PostgreSQL 18 container (review the image first), with no published port and no connection to production. Create a temporary env file with an independent random POSTGRES_PASSWORD; chmod 600, never commit it. Then:

~~~bash
sudo docker run --rm -d --name fullhouse-restore-drill --network none --env-file ./restore-drill.env postgres:18.7
sudo docker exec fullhouse-restore-drill pg_isready -U postgres
sudo docker exec fullhouse-restore-drill createdb -U postgres auth_restore
sudo docker exec fullhouse-restore-drill createdb -U postgres billing_restore
set -o pipefail
age -d -i "$AGE_KEY" "$BACKUP_DIR/fullhouse_auth.dump.age" | sudo docker exec -i fullhouse-restore-drill pg_restore -U postgres -d auth_restore --no-owner --no-privileges --exit-on-error
age -d -i "$AGE_KEY" "$BACKUP_DIR/fullhouse_billing.dump.age" | sudo docker exec -i fullhouse-restore-drill pg_restore -U postgres -d billing_restore --no-owner --no-privileges --exit-on-error
sudo docker exec fullhouse-restore-drill psql -U postgres -d auth_restore -c '\\dt'
sudo docker exec fullhouse-restore-drill psql -U postgres -d billing_restore -c '\\dt'
~~~

This is a data/archive restoration drill, not production role/permission acceptance. Review expected schema and application-specific data without dumping sensitive rows. After testing, stop the disposable container, verify its temporary data storage has been removed, and delete the temporary credential file. Full restoration must also rehearse correct roles/ownership and application behavior. Inspect globals SQL before applying it; never replay cluster-wide globals blindly into an existing cluster. Verify Auth accounts/realm keys and Billing migration history, subscriptions and event IDs with application-level tests. Record restore duration and latest successful recovery point; destroy test secrets/data securely afterwards. Do not restore production databases into an internet-exposed rehearsal environment.

## 8. Prepare release branches and restricted host receivers

Read [service-deployment.md](service-deployment.md) for the trust model, exact signing protocol, receiver validation and failure handling. Confirm both service repositories' reviewed main contains release/deploy workflows and an eligible annotated version tag generated by green main CI. If main is still a template, open and review develop-to-main promotion PRs first. No direct develop deployment. Auth and Billing may pin different immutable CommonWork commits; do not assume the latest main helper is compatible. Inspect both release.yml and deploy.yml in each reviewed service revision and require consistent pins within that service. Rehearse the exact installed helper and service release.

### Exact workstation checkout, build and transfer Verify .NET 10 SDK using dotnet --list-sdks; authenticate Git to the repositories on the workstation only.

~~~bash
umask 077
mkdir -p ~/fullhouse-vps-provisioning
cd ~/fullhouse-vps-provisioning
git clone https://github.com/FullHouseDevelopment/CommonWork.git
git clone https://github.com/FullHouseDevelopment/FullHouse.Auth.git
git clone https://github.com/FullHouseDevelopment/FullHouse.Billing.git
svc=auth
repo=FullHouse.Auth
git -C "$repo" fetch origin main
git -C "$repo" show origin/main:.github/workflows/release.yml
git -C "$repo" show origin/main:.github/workflows/deploy.yml
~~~

If workflows are missing, complete the reviewed promotion first. Copy their identical reviewed CommonWork SHA. Repeat the following with svc=billing and repo=FullHouse.Billing and its own pin, in a new empty staging directory.

~~~bash
COMMONWORK_SHA=REPLACE_WITH_REVIEWED_SHA
stage="$HOME/fullhouse-vps-provisioning/stage-$svc"
mkdir -m 700 "$stage"
cd "$HOME/fullhouse-vps-provisioning/CommonWork"
git fetch origin
git checkout --detach "$COMMONWORK_SHA"
dotnet publish tools/Deployment/Deployment.csproj -c Release -r linux-x64 --self-contained true -o "$stage/helper"
install -m 0755 deploy/receive.sh deploy/check-public-boundary.sh "$stage/helper/"
git -C "../$repo" show origin/main:deploy/receive.sh > "$stage/service-receive.sh"
chmod 0755 "$stage/service-receive.sh"
test -x "$stage/helper/FullHouse.Deployment"
ls "$stage/helper/profiles"
cd "$stage"
tar -czf "receiver-$svc.tar.gz" helper service-receive.sh
sha256sum "receiver-$svc.tar.gz" > "receiver-$svc.sha256"
cat "receiver-$svc.sha256"
ssh fullhouse-vps "umask 077; mkdir -p ~/receiver-$svc"
scp "receiver-$svc.tar.gz" "receiver-$svc.sha256" "fullhouse-vps:receiver-$svc/"
~~~

On VPS:

~~~bash
svc=auth
cd "$HOME/receiver-$svc"
sha256sum -c "receiver-$svc.sha256"
sha256sum "receiver-$svc.tar.gz"
tar -tzf "receiver-$svc.tar.gz"
~~~

Compare digest independently against workstation and inspect archive entries. Only then mkdir -m 700 extracted and tar -xzf "receiver-$svc.tar.gz" -C extracted. Install using next block. Never install a privileged helper from an incoming release.

Example VPS initial install after verified extraction (repeat with svc=billing and its own matching helper/wrapper):

~~~bash
svc=auth
sudo install -d -o root -g root -m 0700 "/srv/fullhouse/$svc"
sudo install -d -o root -g root -m 0755 "/usr/local/libexec/fullhouse-$svc-deployment"
cd "$HOME/receiver-$svc/extracted"
sudo cp -a helper/. "/usr/local/libexec/fullhouse-$svc-deployment/"
sudo chown -R root:root "/usr/local/libexec/fullhouse-$svc-deployment"
sudo chmod -R go-w "/usr/local/libexec/fullhouse-$svc-deployment"
sudo chmod 0755 "/usr/local/libexec/fullhouse-$svc-deployment/FullHouse.Deployment" "/usr/local/libexec/fullhouse-$svc-deployment/receive.sh"
sudo install -o root -g root -m 0755 service-receive.sh "/usr/local/sbin/fullhouse-$svc-deploy"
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

These commands are first-time only; do not truncate existing authorized_keys on repeat. On the workstation generate separate noninteractive CI keys, stored securely in a single private directory. Use this same directory for section 9 and the SSH tests:

~~~bash
mkdir -p ~/fullhouse-vps-provisioning/keys
chmod 700 ~/fullhouse-vps-provisioning/keys
cd ~/fullhouse-vps-provisioning/keys
umask 077
ssh-keygen -t ed25519 -N '' -f auth-deploy
ssh-keygen -t ed25519 -N '' -f billing-deploy
~~~

Workstation: scp auth-deploy.pub billing-deploy.pub fullhouse-vps:~/

VPS (new authorized_keys files only):

~~~bash
for svc in auth billing; do
    account="fullhouse-$svc-deploy"
    { printf 'restrict,command="sudo -n /usr/local/sbin/fullhouse-%s-deploy" ' "$svc"; cat "$HOME/$svc-deploy.pub"; } | sudo tee "/home/$account/.ssh/authorized_keys" >/dev/null
    sudo chmod 0644 "/home/$account/.ssh/authorized_keys"
done
~~~

Expected format (matching public key on each line):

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

Extend the original SSH AllowUsers line with sudoedit /etc/ssh/sshd_config.d/00-fullhouse-hardening.conf (replace, do not duplicate):

~~~sshconfig
AllowUsers yaref92 fullhouse-auth-deploy fullhouse-billing-deploy
~~~

Run sudo sshd -t, sudo sshd -T, sudo systemctl reload ssh. Verify a fresh personal login before closing the original session.

**Gate:** after generating vps-known_hosts in section 9, test from workstation (use actual IP and -p if nondefault):

~~~bash
ssh -T -o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile=./vps-known_hosts -i ./auth-deploy fullhouse-auth-deploy@VPS_IP id
ssh -T -o BatchMode=yes -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes -o UserKnownHostsFile=./vps-known_hosts -i ./auth-deploy fullhouse-billing-deploy@VPS_IP id
~~~

First request must reach the forced receiver and reject id, not execute it; second must reject authentication. Repeat inversely for Billing, test a PTY and forwarding request (must not be granted). Test cross-service keys and arbitrary sudo commands are denied; rehearse a valid signed bundle on a disposable host before production. Do not stream a real release until ready. Rootful Docker/approved release images remain privileged; receiver checks are not full sandboxing.

## 9. GitHub environments and release signing

For each service create separate signing keys on the trusted workstation:

~~~bash
cd ~/fullhouse-vps-provisioning/keys
umask 077
for svc in auth billing; do
    openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$svc-signing.pem"
    openssl pkey -in "$svc-signing.pem" -pubout -out "$svc-signing.pub.pem"
done
~~~

Private signing PEM belongs only in the protected release environment (and approved secure recovery custody); never transfer it to the VPS or commit it. Install the independently verified public PEM on the VPS at /srv/fullhouse/auth/release-signing.pub.pem and /srv/fullhouse/billing/release-signing.pub.pem, root:root 0600.

Transfer public signing keys only (workstation):

~~~bash
scp auth-signing.pub.pem billing-signing.pub.pem fullhouse-vps:~/
sha256sum auth-signing.pub.pem billing-signing.pub.pem
~~~

VPS:

~~~bash
for svc in auth billing; do
    sudo install -o root -g root -m 0600 "$HOME/$svc-signing.pub.pem" "/srv/fullhouse/$svc/release-signing.pub.pem"
    sudo sha256sum "/srv/fullhouse/$svc/release-signing.pub.pem"
done
sudo ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub
~~~

Compare checksums independently. Verify host fingerprint from OVH console and construct known_hosts on workstation:

~~~bash
scp fullhouse-vps:/etc/ssh/ssh_host_ed25519_key.pub ./vps-host-ed25519.pub
SSH_HOST=REPLACE_WITH_ACTUAL_VPS_IP_OR_DIRECT_DNS
SSH_PORT=22
host="$SSH_HOST"
if [ "$SSH_PORT" != 22 ]; then host="[$SSH_HOST]:$SSH_PORT"; fi
printf '%s %s\n' "$host" "$(awk '{print $1, $2}' ./vps-host-ed25519.pub)" > ./vps-known_hosts
ssh-keygen -lf ./vps-known_hosts
~~~

Compare fingerprint to console; perform restricted SSH tests in section 8.

In browser open each repository → Settings → Environments → New environment. Create release and production. Under deployment branches and tags choose Selected branches and tags and add branch main (these workflows dispatch from main). Configure required reviewers and self-review prevention where supported. Save. Use Add environment secret or Add environment variable in the matching environment, not repository-wide settings:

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

## 10. APT service (AutoDev)

Authoritative existing runbooks recovered from AutoDev: [APT CI provisioning](https://github.com/FullHouseDevelopment/AutoDev/blob/8f755207e6a668dcd4a8e746bc77a47e165db800/docs/apt-ci-provisioning.md), [APT CI publication](https://github.com/FullHouseDevelopment/AutoDev/blob/8f755207e6a668dcd4a8e746bc77a47e165db800/docs/apt-ci-publication.md), and [APT infrastructure](https://github.com/FullHouseDevelopment/AutoDev/blob/8f755207e6a668dcd4a8e746bc77a47e165db800/docs/apt-publishing-infrastructure.md). Check the actual approved publication revision before deploying. Do not confuse old manual archive with newer probe/migration protocol.

Previous configuration: apt.full-house.dev → company-tunnel → Nginx 127.0.0.1:8081; root /srv/company-apt/current, separate authenticated /stable/ and /snapshot/, unmatched paths 404. Both InRelease paths returned 401 without credentials.

1. Recover trusted public keyrings, archive generations and per-Box credentials from secure storage. Do not regenerate signing keys blindly. If establishing a genuinely new feed, follow the APT provisioning guide's distinct stable/snapshot signing-subkey and SSH key generation.
2. On VPS run sudo apt install nginx apache2-utils apt-utils gpgv gzip. For a fresh host remove only the packaged default site symlink if present: sudo unlink /etc/nginx/sites-enabled/default. Preserve other sites. Default Nginx may temporarily bind port 80; keep UFW deny in place.
3. Follow APT CI provisioning in order: build reviewed publisher on workstation, provision apt-publisher/apt-web, workspace, public keyrings, suite configs and forced commands, probe and migration gates. Only after its restricted sshd configuration is installed, add apt-publisher to the existing AllowUsers line (preserve personal and Auth/Billing accounts), validate sshd -t, reload and test new personal login. No sudo or Docker access for apt-publisher. Never point Nginx at the probe.
4. Restore protected reader credential files or provision distinct files in a dedicated readable directory. Example fresh layout (verify www-data is actual worker group):

~~~bash
sudo install -d -o root -g www-data -m 0750 /etc/company-apt-readers
sudo htpasswd -cB /etc/company-apt-readers/stable.htpasswd REPLACE_WITH_BOX_READER_LOGIN
sudo htpasswd -cB /etc/company-apt-readers/snapshot.htpasswd REPLACE_WITH_AUTHORIZED_SNAPSHOT_READER_LOGIN
sudo chown root:www-data /etc/company-apt-readers/*.htpasswd
sudo chmod 0640 /etc/company-apt-readers/*.htpasswd
~~~

Use -c only for first creation; omit it for additional readers or rotation. Enter passwords interactively. Nginx must have read/search access to activated archive only, not incoming, signing keys or workspace; follow the APT guide's apt-web group procedure. The separate reader directory above is a proposed fresh-host layout, not a recovered existing credential path.

5. After a valid signed archive has been restored/activated using the APT procedure, run sudoedit /etc/nginx/sites-available/company-apt. Example for new reader layout:

~~~nginx
server {
    listen 127.0.0.1:8081;
    server_name apt.full-house.dev;
    root /srv/company-apt/current;
    autoindex off;
    location /stable/ {
        auth_basic "Full House stable";
        auth_basic_user_file /etc/company-apt-readers/stable.htpasswd;
        try_files $uri =404;
    }
    location /snapshot/ {
        auth_basic "Full House snapshot";
        auth_basic_user_file /etc/company-apt-readers/snapshot.htpasswd;
        try_files $uri =404;
    }
    location / { return 404; }
}
~~~

~~~bash
sudo ln -s /etc/nginx/sites-available/company-apt /etc/nginx/sites-enabled/company-apt
sudo nginx -t
sudo systemctl enable --now nginx
sudo systemctl reload nginx
sudo ss -lntp | grep ':8081'
~~~

Create symlink only if absent. Check no unintended 80/443 listener. Set tunnel route as section 6. Test local and public access:

~~~bash
for suite in stable snapshot; do
    curl -sS -o /dev/null -w '%{http_code}\n' "https://apt.full-house.dev/$suite/dists/$suite/InRelease"
    curl -sS -o /dev/null -w '%{http_code}\n' -H 'Host: apt.full-house.dev' "http://127.0.0.1:8081/$suite/dists/$suite/InRelease"
done
curl -fsS -u REPLACE_WITH_STABLE_READER_LOGIN https://apt.full-house.dev/stable/dists/stable/InRelease -o /tmp/fullhouse-stable.InRelease
~~~

Anonymous checks must return 401; authorized request must return 200 and gpgv with independently trusted stable keyring must succeed. Test wrong/revoked credentials, snapshot permissions, pool/by-hash paths, apt update and paired exact-version installation on an isolated Box per AutoDev runbook. Do not disable signature checks or enable publication before probe/migration acceptance.

## 11. Auth production configuration

On VPS (fresh empty database only for bootstrap):

~~~bash
sudo install -d -o root -g root -m 0700 /srv/fullhouse/auth
for name in database runtime bootstrap; do
    p="/srv/fullhouse/auth/$name.env"
    sudo test -e "$p" || sudo install -o root -g root -m 0600 /dev/null "$p"
done
sudoedit /srv/fullhouse/auth/database.env
sudoedit /srv/fullhouse/auth/runtime.env
sudoedit /srv/fullhouse/auth/bootstrap.env
sudo ls -ld /srv/fullhouse/auth
sudo ls -l /srv/fullhouse/auth
~~~

Paste the corresponding templates below, replacing all placeholders. For an existing realm do not create bootstrap.env. Generate independent WEB_CLIENT_SECRET and bootstrap password with openssl rand -hex 32; use the already-created DB password. Do not print files into logs.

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

Read Auth's controlled deployment guide, not its legacy local/manual Compose examples. Review CI, exact tag, image security and disposable rehearsal results. With DEPLOY_ENABLED=false, open [Auth Actions](https://github.com/FullHouseDevelopment/FullHouse.Auth/actions) → Publish selected release → Run workflow. Select branch main, enter the actual annotated vMAJOR.MINOR.PATCH tag, check dry_run and service_only (unless deliberately publishing eligible SDK packages), then click Run workflow. If the workflow is absent from the default branch, finish the reviewed promotion first. Do not choose an arbitrary tag. Review the results and complete the acceptance gates in the shared guide. Dispatch again with dry_run=false, approve the protected release and confirm the signed artifacts exist. Do not overwrite immutable releases.

Only after operator provisioning review, backup restoration and applicable rehearsal evidence: set DEPLOY_ENABLED=true in production, dispatch **Deploy published service** on main with the published tag and target=production, approve. The receiver manages image loading, database backup, startup and health checks. Do not manually pull, build or migrate in parallel. On a failed or timed-out deployment inspect host state and RECOVERY_REQUIRED before retry.

~~~bash
curl -fsS https://auth.full-house.dev/realms/fullhouse/.well-known/openid-configuration | jq '{issuer,jwks_uri,authorization_endpoint,token_endpoint}'
sudo docker ps
~~~

Issuer must be exactly https://auth.full-house.dev/realms/fullhouse. Verify the trusted proxy source and HTTPS redirects, and anonymous admin denial. Using the secured admin console, create a named administrator with MFA, test a new login, delete the bootstrap account, remove bootstrap.env and recreate Keycloak without the bootstrap override using the reviewed deployed Compose/receiver procedure. Inspect the effective environment without dumping secrets. If the exact supported recreation procedure is unclear, stop and review the receiver; do not run local compose commands against production. Test email connection and actual email verification/reset delivery before enabling public registration. Test standard code+PKCE login, logout, SSO and persistence across restart; keep registration disabled until acceptance.

## 13. Billing sandbox configuration and deployment

On VPS:

~~~bash
sudo install -d -o root -g root -m 0700 /srv/fullhouse/billing
for name in database runtime; do
    p="/srv/fullhouse/billing/$name.env"
    sudo test -e "$p" || sudo install -o root -g root -m 0600 /dev/null "$p"
done
sudoedit /srv/fullhouse/billing/database.env
~~~

Paste exactly:

~~~dotenv
PGHOST=172.30.240.1
PGPORT=5432
PGDATABASE=fullhouse_billing
PGUSER=fullhouse_billing
PGPASSWORD=REPLACE_WITH_ACTUAL_32_OR_MORE_HEX_PASSWORD
PGSSLMODE=require
~~~

Then sudoedit /srv/fullhouse/billing/runtime.env and fill the runtime template below after obtaining Stripe values. Remove ConnectionStrings__Billing from runtime.env.

In https://dashboard.stripe.com/ select the intended sandbox (confirm that test mode is active). Open Product catalogue → Add product; create the approved product and a fixed recurring price in the intended currency/interval, save and record price_... . In Developers/API keys (or Workbench/API keys), obtain the sandbox secret key (sk_test_...). In Settings → Billing → Customer portal, enable payment-method management and end-of-period cancellation only; disable plan switching, trials, promotions and immediate cancellation. In Workbench → Webhooks/Event destinations → Add destination, select account events, choose webhook endpoint and enter https://billing.full-house.dev/v1/webhooks/stripe. Save the endpoint-specific signing secret (whsec_...) to the password manager; it is not the Stripe CLI listener secret. Keep live mode untouched. Configure checkout.session.completed, checkout.session.async_payment_succeeded, checkout.session.async_payment_failed, applicable customer.subscription and invoice events listed in the reviewed Billing README. Check the compatible API version. No live keys, real payments, arbitrary client-provided return URLs or wildcard clients.

In the secured Keycloak admin console choose realm fullhouse → Clients → Create client → OpenID Connect. Enter the exact client ID that will be in the Billing product's Clients list. For confidential backend apps enable client authentication and save the unique secret only in its server-side secret store; for browser/native apps disable client authentication. Enable Standard flow only; disable implicit/direct grants and service accounts; require PKCE S256. Set exact approved redirect/logout URLs and web origins (no wildcard). Under Client scopes attach only the approved optional billing.read and, for authorized confidential clients, billing.write scopes; verify the existing audience mapper supplies fullhouse-billing when requested. Disable Full scope allowed. Use access tokens, not ID tokens, and verify iss, aud, sub, azp and scope via cryptographic token validation. Follow the reviewed Auth consumer contract.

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

Use the reviewed .env.example as reference, not a production file to copy verbatim. Confirm all placeholder values are replaced and no secrets printed. Install and externally verify the reviewed public ingress policy for the exact approved Billing product IDs
before enabling deployments (see [Public ingress policy and cutover](public-ingress.md)).
Repeat Auth's publish dry run, actual signed publication, enablement and protected deployment for Billing. Its receiver coordinates quiescence, backup, selected-image EF migration and migration-aware readiness. Never manually run parallel migrations.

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

This runbook specifies a proposed fresh-host baseline; commands have not been executed against an OVH VPS in this documentation change. Confirm the actual Ubuntu version, VPS capacity, provider tunnel management mode, SMTP provider, client URLs, backup target/retention/recovery objectives, APT migration/restore state and actual service release tags. The example daily backup schedule, personal username, UTC, hostname, APT reader-file layout and unprivileged token-file service using systemd LoadCredential are operator defaults, not established product requirements. The current supported PostgreSQL require TLS mode encrypts without verifying server identity. Review these decisions before production. Neither this document nor a green CI run proves real host readiness.

See also [OVHcloud VPS documentation](https://help.ovhcloud.com/), [Ubuntu OpenSSH](https://documentation.ubuntu.com/server/how-to/security/openssh-server/), [Docker firewall behavior](https://docs.docker.com/engine/network/packet-filtering-firewalls/), and [PostgreSQL 18 client authentication](https://www.postgresql.org/docs/18/client-authentication.html).

