# Self-hosting Tessra

Tessra runs as one container with one port (8080) and one data volume (`/data`). It needs no external database, cache or queue. Files live on local disk or in an S3-compatible bucket.

> **Status:** Tessra 0.1 is an early release. Read the release notes before each upgrade.

| Guide | What it covers |
| --- | --- |
| [Install with Docker](install.md) | Compose file, first-run setup, what lives in `/data` |
| [Configuration](configuration.md) | Every setting, environment variables, secrets from files |
| [Reverse proxies and HTTPS](reverse-proxy.md) | Caddy, nginx, Traefik, Nginx Proxy Manager, Cloudflare limits |
| [DigitalOcean](digitalocean.md) | One-script Droplet install with automatic HTTPS and daily backups |
| [Backup and restore](backup-restore.md) | Making, checking and restoring backups, moving to a new server |
| [Upgrades](upgrades.md) | Updating safely and rolling back |
| [Users](users.md) | Roles, adding people, resetting, disabling and deleting accounts |
| [Troubleshooting](troubleshooting.md) | Health checks, logs, common errors, account recovery |

## Requirements

- Docker with Compose v2. The published image runs on `linux/amd64` and `linux/arm64`.
- A domain name and HTTPS for anything beyond local testing. Browsers refuse the secure session cookie over plain HTTP on a public address, and ShareX tokens travel in a header.
- Disk for your files plus headroom. By default Tessra refuses uploads to local storage when less than 512 MB would remain free.
