# Reverse proxies and HTTPS

Run Tessra behind a reverse proxy that terminates HTTPS and forwards everything on one host name to port 8080. Tessra serves the dashboard, API, share pages (`/s/`), deletion pages (`/d/`) and health checks (`/health/`) from that one origin. Do not split them across hosts or paths.

Whatever proxy you use:

- Set `Tessra__BaseUrl` to the public `https://` address.
- Allow request bodies at least as large as `Tessra__MaxUploadBytes` (or, if only the web app uploads large files, `Tessra__ResumableUploads__ChunkBytes`), and long enough timeouts for your slowest upload. Disable request buffering if the proxy supports it, so uploads stream.
- Do not compress or rewrite responses from `/s/*/raw`. Tessra marks them `no-transform`; most proxies respect that.
- If Tessra is reachable only through the proxy, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so it sees real client addresses (see [Configuration](configuration.md#aspnet-core-settings)).

## Caddy

Caddy gets and renews certificates by itself, and has no body size limit by default.

```caddyfile
files.example.com {
	encode zstd gzip
	header Strict-Transport-Security "max-age=31536000"
	reverse_proxy tessra:8080
}
```

The [DigitalOcean installer](digitalocean.md) sets this up for you.

## nginx

```nginx
server {
    listen 443 ssl;
    http2 on;
    server_name files.example.com;
    # ssl_certificate / ssl_certificate_key ...

    client_max_body_size 100m;      # at least Tessra__MaxUploadBytes
    proxy_request_buffering off;
    proxy_read_timeout 300s;
    proxy_send_timeout 300s;

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

nginx's default `client_max_body_size` is 1 MB, which rejects most screenshots with `413`.

## Nginx Proxy Manager

Add a proxy host for your domain pointing at `tessra` port `8080` (or the host's IP), request a certificate on the SSL tab, and under **Advanced** add:

```nginx
client_max_body_size 100m;
proxy_request_buffering off;
```

## Traefik

```yaml
services:
  tessra:
    image: ghcr.io/brostro/tessra:0.1
    labels:
      - traefik.enable=true
      - traefik.http.routers.tessra.rule=Host(`files.example.com`)
      - traefik.http.routers.tessra.entrypoints=websecure
      - traefik.http.routers.tessra.tls.certresolver=letsencrypt
      - traefik.http.services.tessra.loadbalancer.server.port=8080
```

Traefik does not limit body size unless you add a `buffering` middleware. If you do, set `maxRequestBodyBytes` to at least `Tessra__MaxUploadBytes`.

## Cloudflare proxy and Cloudflare Tunnel

Cloudflare's proxy (the orange cloud) and Cloudflare Tunnel cap request bodies by plan: 100 MB on Free and Pro at the time of writing. Larger uploads fail at Cloudflare with `413` before they reach Tessra, whatever `Tessra__MaxUploadBytes` says. The web app sends files larger than `Tessra__ResumableUploads__ChunkBytes` (8 MiB) in pieces, so browser uploads are not affected and `Tessra__MaxUploadBytes` can go above the limit. ShareX and other clients that use the single-request `/api/v1/uploads` endpoint are still capped by Cloudflare, so either keep `Tessra__MaxUploadBytes` at or below your plan's limit so the error comes from Tessra, or serve Tessra on a DNS-only (grey cloud) record. Cloudflare also ends a request that waits more than 100 seconds for a response; when finishing a very large upload takes longer, the web app checks back and picks up the result.

## Tailscale or LAN only

For a private installation, set `Tessra__BaseUrl` to the address you use (for example `https://tessra.tailnet-name.ts.net` with `tailscale serve`). Links shared from it only work for people on the same network.
