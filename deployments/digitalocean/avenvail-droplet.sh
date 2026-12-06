#!/usr/bin/env bash
# Installs Avenvail with automatic HTTPS on a fresh Ubuntu Droplet.
# Run over SSH: sudo bash avenvail-droplet.sh
# Fill in the values below. Empty values are asked for when run from a terminal; keys are asked for without echo.
# Leave the keys and tokens empty if you paste this into "Add initialization scripts": anything on the Droplet
# can read initialization scripts back from the metadata service for as long as the Droplet exists.

DOMAIN=""
ACME_EMAIL=""
# "true" when DOMAIN is proxied by Cloudflare (orange cloud), so Avenvail sees visitors' addresses instead of
# Cloudflare's. Caddy then takes the client address only from requests that come from Cloudflare's IP ranges.
# The ranges are copied into the Caddyfile at install time; run the script again to refresh them.
CLOUDFLARE_PROXY="false"

# Optional S3-compatible bucket for uploaded files. Leave S3_BUCKET empty to keep them on the Droplet.
# Cloudflare R2:       S3_ENDPOINT="https://<account_id>.r2.cloudflarestorage.com"
# DigitalOcean Spaces: S3_ENDPOINT="https://<region>.digitaloceanspaces.com"
# S3_REGION, S3_PATH_STYLE and S3_CONDITIONAL_WRITES are worked out from the endpoint when left empty.
S3_ENDPOINT=""
S3_BUCKET=""
S3_ACCESS_KEY=""
S3_SECRET_KEY=""
S3_REGION=""
S3_PATH_STYLE=""
S3_CONDITIONAL_WRITES=""

# Daily backups into /opt/avenvail/backups, keeping this many. 0 turns them off.
BACKUP_KEEP="7"
# With a bucket, "false" leaves file contents out of backups; protect the bucket another way.
BACKUP_FILES="true"

AVENVAIL_IMAGE="ghcr.io/avenvail/avenvail:0.10"
# Only for a private image: the registry login is used when both are set.
REGISTRY_USER=""
REGISTRY_TOKEN=""
AVENVAIL_DIR="/opt/avenvail"

set -euo pipefail
umask 077
touch /var/log/avenvail-install.log
chmod 600 /var/log/avenvail-install.log
exec > >(tee -a /var/log/avenvail-install.log) 2>&1
umask 022

ask() {
  local var=$1 prompt=$2
  if [ -z "${!var}" ] && [ -t 0 ]; then
    read -r -p "$prompt" "${var?}"
  fi
}

ask_secret() {
  local var=$1 prompt=$2
  if [ -z "${!var}" ] && [ -t 0 ]; then
    read -r -s -p "$prompt" "${var?}"
    echo
  fi
}

fail() { echo "$1" >&2; exit 1; }

boolean() {
  local var=$1
  case "${!var,,}" in
    true|false) printf -v "$var" '%s' "${!var,,}" ;;
    *) fail "$var must be \"true\" or \"false\", not \"${!var}\"." ;;
  esac
}

if [ ! -t 0 ] && { [ -n "$S3_ACCESS_KEY$S3_SECRET_KEY" ] || [ -n "$REGISTRY_TOKEN" ]; }; then
  echo "Warning: keys in an initialization script stay readable from the Droplet's metadata service. Rotate them, and next time leave them empty and run this script over SSH."
fi

ask DOMAIN "Domain for Avenvail (e.g. files.example.com): "
[ -n "$DOMAIN" ] || fail "DOMAIN is required."
[[ "$BACKUP_KEEP" =~ ^[0-9]+$ ]] || fail "BACKUP_KEEP must be a whole number, not \"$BACKUP_KEEP\"."
boolean BACKUP_FILES
boolean CLOUDFLARE_PROXY

if [ -n "$S3_BUCKET" ]; then
  S3_ENDPOINT=${S3_ENDPOINT%/}
  case "$S3_ENDPOINT" in
    https://?*) ;;
    *) fail "S3_ENDPOINT must start with https://" ;;
  esac
  ask S3_ACCESS_KEY "S3 access key ID: "
  ask_secret S3_SECRET_KEY "S3 secret access key (not shown): "
  if [ -z "$S3_ACCESS_KEY" ] || [ -z "$S3_SECRET_KEY" ]; then
    fail "S3_ACCESS_KEY and S3_SECRET_KEY are required with S3_BUCKET. Run this script over SSH to enter them."
  fi
  host=${S3_ENDPOINT#https://}
  host=${host%%/*}
  case "$host" in
    *.r2.cloudflarestorage.com) region=auto path_style=true conditional=true ;;
    *.digitaloceanspaces.com) region=${host%%.*} path_style=false conditional=false ;;
    s3.*.amazonaws.com) region=${host#s3.} region=${region%.amazonaws.com} path_style=false conditional=true ;;
    *) region=us-east-1 path_style=true conditional=true ;;
  esac
  S3_REGION=${S3_REGION:-$region}
  S3_PATH_STYLE=${S3_PATH_STYLE:-$path_style}
  S3_CONDITIONAL_WRITES=${S3_CONDITIONAL_WRITES:-$conditional}
  boolean S3_PATH_STYLE
  boolean S3_CONDITIONAL_WRITES
fi

export DEBIAN_FRONTEND=noninteractive
if ! command -v docker >/dev/null; then
  curl -fsSL https://get.docker.com | sh
fi

if command -v ufw >/dev/null; then
  ufw allow OpenSSH
  ufw allow 80/tcp
  ufw allow 443/tcp
  ufw allow 443/udp
  ufw --force enable
fi

if [ -n "$REGISTRY_USER" ]; then
  ask_secret REGISTRY_TOKEN "Registry token for $REGISTRY_USER (not shown): "
fi
if [ -n "$REGISTRY_USER" ] && [ -n "$REGISTRY_TOKEN" ]; then
  registry=${AVENVAIL_IMAGE%%/*}
  case "$registry" in
    *.*|*:*|localhost) ;;
    *) registry=docker.io ;;
  esac
  echo "$REGISTRY_TOKEN" | docker login "$registry" -u "$REGISTRY_USER" --password-stdin
fi

mkdir -p "$AVENVAIL_DIR/backups"
cd "$AVENVAIL_DIR"
# The container runs as UID 1654.
chown 1654 backups
chmod 700 backups

if [ ! -f .env ]; then
  umask 077
  {
    echo "Avenvail__BaseUrl=https://$DOMAIN"
    if [ -n "$S3_BUCKET" ]; then
      echo "Avenvail__Storage__Provider=s3"
      echo "Avenvail__Storage__S3__ServiceUrl=$S3_ENDPOINT"
      echo "Avenvail__Storage__S3__Region=$S3_REGION"
      echo "Avenvail__Storage__S3__Bucket=$S3_BUCKET"
      echo "Avenvail__Storage__S3__AccessKey=$S3_ACCESS_KEY"
      echo "Avenvail__Storage__S3__SecretKey=$S3_SECRET_KEY"
      echo "Avenvail__Storage__S3__ForcePathStyle=$S3_PATH_STYLE"
      echo "Avenvail__Storage__S3__ConditionalWrites=$S3_CONDITIONAL_WRITES"
    fi
  } > .env
  umask 022
fi

cloudflare_ranges=""
if [ "$CLOUDFLARE_PROXY" = true ]; then
  cloudflare_ranges=$(curl -fsS --max-time 15 https://www.cloudflare.com/ips-v4 && echo && curl -fsS --max-time 15 https://www.cloudflare.com/ips-v6) ||
    fail "Could not download Cloudflare's IP ranges from https://www.cloudflare.com/ips-v4 and ips-v6."
  cloudflare_ranges=$(echo $cloudflare_ranges)
fi

{
  if [ -n "$ACME_EMAIL" ] || [ -n "$cloudflare_ranges" ]; then
    printf '{\n'
    [ -z "$ACME_EMAIL" ] || printf '\temail %s\n' "$ACME_EMAIL"
    if [ -n "$cloudflare_ranges" ]; then
      printf '\tservers {\n\t\ttrusted_proxies static %s\n\t\tclient_ip_headers CF-Connecting-IP\n\t}\n' "$cloudflare_ranges"
    fi
    printf '}\n\n'
  fi
  printf '%s {\n\tencode zstd gzip\n\theader Strict-Transport-Security "max-age=31536000"\n' "$DOMAIN"
  if [ -n "$cloudflare_ranges" ]; then
    # Caddy appends Cloudflare's address to X-Forwarded-For; Avenvail reads the last entry, so send only the visitor's.
    printf '\treverse_proxy avenvail:8080 {\n\t\theader_up X-Forwarded-For {client_ip}\n\t}\n'
  else
    printf '\treverse_proxy avenvail:8080\n'
  fi
  printf '}\n'
} > Caddyfile

cat > compose.yaml <<EOF
services:
  avenvail:
    image: $AVENVAIL_IMAGE
    restart: unless-stopped
    env_file: .env
    environment:
      ASPNETCORE_FORWARDEDHEADERS_ENABLED: "true"
    volumes:
      - avenvail-data:/data
      - ./backups:/backups

  caddy:
    image: caddy:2.10
    restart: unless-stopped
    ports:
      - "80:80"
      - "443:443"
      - "443:443/udp"
    volumes:
      - ./Caddyfile:/etc/caddy/Caddyfile:ro
      - caddy-data:/data
      - caddy-config:/config
    depends_on:
      - avenvail

volumes:
  avenvail-data:
  caddy-data:
  caddy-config:
EOF

docker compose pull
docker compose up -d

probe() { docker compose exec -T caddy wget -qO- "http://avenvail:8080$1" 2>/dev/null; }
for _ in $(seq 1 90); do
  probe /health/ready >/dev/null && break
  sleep 2
done

shown=""
if probe /api/v1/setup | grep -q '"required":true'; then
  secret=$(docker compose exec -T avenvail cat /data/bootstrap-secret)
  step2="Open https://$DOMAIN and create the administrator with this one-time setup secret:

   $secret"
  # The printed summary also lands in cloud-init's log, so the secret stays in the root-only file.
  shown="Open https://$DOMAIN and create the administrator with the one-time setup secret. To see it, run:

   sudo cat /root/avenvail-setup.txt"
elif probe /health/ready >/dev/null; then
  step2="Setup is already complete. Sign in at https://$DOMAIN."
else
  step2="Avenvail has not started yet. Check: cd $AVENVAIL_DIR && docker compose logs avenvail"
fi

if [ "$BACKUP_KEEP" -gt 0 ]; then
  no_blobs=""
  if [ "$BACKUP_FILES" = "false" ] && grep -q '^Avenvail__Storage__Provider=s3$' .env; then
    no_blobs=" --no-blobs"
  fi
  cat > /etc/cron.d/avenvail-backup <<EOF
30 3 * * * root cd $AVENVAIL_DIR && docker compose exec -T avenvail dotnet Avenvail.Api.dll admin backup /backups/ --keep $BACKUP_KEEP$no_blobs >> /var/log/avenvail-backup.log 2>&1
EOF
  if [ -n "$no_blobs" ]; then
    backups="Backups of the database and keys, without file contents, run daily at 03:30 UTC into $AVENVAIL_DIR/backups (the newest $BACKUP_KEEP are kept). Protect the bucket separately, and copy the backups off the Droplet too."
  else
    backups="Backups run daily at 03:30 UTC into $AVENVAIL_DIR/backups (the newest $BACKUP_KEEP are kept). Copy them off the Droplet too."
  fi
else
  rm -f /etc/cron.d/avenvail-backup
  backups="Daily backups are off."
fi

ip=$(curl -fsS --max-time 5 http://169.254.169.254/metadata/v1/interfaces/public/0/ipv4/address 2>/dev/null || hostname -I | awk '{print $1}')

summary() {
  cat <<EOF
Avenvail is installed in $AVENVAIL_DIR for https://$DOMAIN

1. Point an A record for $DOMAIN at $ip. HTTPS starts working a minute after DNS resolves.
2. $1

$backups

Patch updates: cd $AVENVAIL_DIR && docker compose pull && docker compose up -d
For a new minor version, change the image tag in $AVENVAIL_DIR/compose.yaml first.
EOF
}

umask 077
summary "$step2" > /root/avenvail-setup.txt
summary "${shown:-$step2}"
