# Production deployment behind nginx (tak.home / tak.mattronix.nl)

How FT-TAK runs in production fronted by a host nginx, as deployed on **tak.home**
(domain **tak.mattronix.nl**), replacing the previous TAK server deployment. This
is the reference for any reverse-proxy deployment.

## Why nginx only fronts *some* ports

FT-TAK differs from typical proxy-fronted TAK deployments in a way that dictates
the whole topology:

- **The previous server** let nginx terminate *all* TLS, including the mutual-TLS
  Marti API — nginx verified the client cert and forwarded it as an `X-Ssl-Cert` header.
- **FT-TAK** terminates its own TLS inside Kestrel and reads the client certificate
  from the live connection (`ctx.Connection.ClientCertificate`). It has **no header
  path** for a proxied client cert.

Consequence: the **mTLS ports must reach the FT-TAK container directly** — nginx
cannot sit in front of them. nginx only fronts the plain-HTTP surfaces (the web UI
and the cert-less enrollment endpoint).

## Port model

| Public port | Terminated by | Backend | Purpose |
|-------------|---------------|---------|---------|
| `443` | **nginx** (Let's Encrypt cert) | web container `127.0.0.1:8088` | Web UI (SPA) + `/api` + `/hub`. `/Marti` is blocked (404). |
| `8446` | **nginx** (Let's Encrypt cert) | api `127.0.0.1:8080` | Certificate **enrollment** — proxy *all* paths (signing + version + clientEndPoints + device-profile). Publicly-trusted cert so phones trust the TLS during enrollment. |
| `8443` | **FT-TAK Kestrel** (FT-TAK CA, mTLS) | api container, direct | Secure **Marti API** — enrolled client presents its cert as identity. |
| `8089` | **FT-TAK Kestrel** (FT-TAK CA, mTLS) | api container, direct | **CoT streaming** (protobuf/XML) for TAK clients. |
| `8087` | none (plaintext) | api `127.0.0.1:8087` | Plaintext CoT — bound to localhost only; not exposed. |
| `8080` | none (plaintext) | api `127.0.0.1:8080` | FT-TAK HTTP API — bound to localhost; nginx reaches it for 443 + 8446. |

The api container is **not** published on `8446` — the host nginx owns that port and
proxies enrollment to the api's plain HTTP `:8080` (enrollment is cert-less, so this
is safe). `8443`/`8089` are published on `0.0.0.0`; `8080`/`8087`/`8088` on
`127.0.0.1` only.

## nginx site: `/etc/nginx/sites-available/fttak`

```nginx
server {
    listen 80;
    server_name tak.mattronix.nl;
    return 301 https://$host$request_uri;
}

server {
    listen 443 ssl;
    server_name tak.mattronix.nl;

    ssl_certificate     /etc/letsencrypt/live/tak.mattronix.nl/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/tak.mattronix.nl/privkey.pem;
    client_max_body_size 100M;

    # Marti is only reachable over mTLS on :8443 — never on the public web port.
    location /Marti { return 404; }

    # SignalR hub: WebSocket upgrade + long idle timeout for map feeds.
    location /hub/ {
        proxy_pass http://127.0.0.1:8088;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_read_timeout 3600s;
        proxy_send_timeout 3600s;
    }

    # SPA + REST API (the web container serves the SPA and proxies /api to the api container).
    location / {
        proxy_pass http://127.0.0.1:8088;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

## nginx site: certificate enrollment on `:8446` (file `fttak_enrollment`)

Uses the **Let's Encrypt** cert so TAK clients trust the TLS handshake during
enrollment, before they hold the FT-TAK CA. It proxies **everything** on `:8446`
to FT-TAK's HTTP api.

> **Proxy the whole port, not just `/Marti/api/tls`.** A TAK client's enrollment
> flow calls more than the signing endpoint — at minimum `/Marti/api/version`,
> `/Marti/api/version/config`, `/Marti/api/clientEndPoints`, and the device-profile
> fetch `/Marti/api/tls/profile/enrollment`. The original proxy block only proxied
> `/Marti/api/tls` and let everything else fall through to a static `root`; under
> FT-TAK that made those calls 404 and **silently broke enrollment** ("can't
> register for a cert"). Proxy all paths and keep no static root.

```nginx
server {
    listen 8446 ssl;
    server_name tak.mattronix.nl;

    ssl_certificate     /etc/letsencrypt/live/tak.mattronix.nl/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/tak.mattronix.nl/privkey.pem;
    client_max_body_size 100M;

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

The signing endpoint (`POST /Marti/api/tls/signClient/v2`) reads the client's
PKCS#10 CSR from the request body and requires HTTP Basic auth; the CSR's common
name must equal the authenticated username. Enrollment is cert-less (no mTLS) by
design, which is why it is safe to front with nginx + a public LE cert.

Other sites on the box are left untouched: the onboarding portal
(`portal.tak.mattronix.nl` → `:5000`) and `vru_https`
(`vru.tak.mattronix.nl` → `:5001`). They route by `server_name` (SNI) on 443, so
they coexist with the FT-TAK 443 block.

## Compose port bindings (`docker-compose.prod.yml`)

```yaml
api:
  environment:
    FtTak__BaseHostname: "tak.mattronix.nl"   # server cert SAN — must match what clients dial
  ports:
    - "127.0.0.1:8080:8080"   # HTTP API/SignalR (nginx: 443 web + 8446 enroll)
    - "127.0.0.1:8087:8087"   # plaintext CoT (localhost only)
    - "8443:8443"             # mTLS Marti API (direct to TAK clients)
    - "8089:8089"             # mTLS CoT stream (direct to TAK clients)
    # NOTE: 8446 intentionally NOT published — host nginx owns it.
web:
  ports:
    - "127.0.0.1:8088:80"     # SPA; nginx 443 proxies here
```

## Deploy / cutover checklist

1. **Free the mTLS ports from nginx first.** nginx must not bind `8443` or `8080`,
   or the api container fails to publish them. Remove the old `8443`/`8080` server
   blocks and `systemctl reload nginx` *before* `docker compose up`.
2. **Data dir ownership.** The aspnet runtime user is **uid/gid 1654**. The host
   bind mount (`./.data`) is root-owned on first create, so the api crash-loops with
   `Access to the path '/data/pki' is denied`. Fix:
   `chown -R 1654:1654 /opt/FT-TAK/.data`.
3. `docker compose -f docker-compose.prod.yml up -d --build`.
4. `nginx -t && systemctl reload nginx`.
5. **Back up `./.data/pki`** (the FT-TAK CA: `ca.pem`, `ca.pfx`, `server.pfx`).
   Losing it invalidates every enrolled device.

## Verifying the deployment

```sh
# Web UI (nginx 443, LE cert)
curl -s -o /dev/null -w "%{http_code}\n" --resolve tak.mattronix.nl:443:127.0.0.1 https://tak.mattronix.nl/          # 200
curl -s -o /dev/null -w "%{http_code}\n" --resolve tak.mattronix.nl:443:127.0.0.1 https://tak.mattronix.nl/Marti/x   # 404

# Enrollment (nginx 8446, LE cert -> api:8080) — ALL these must be 200 (not 404),
# or enrollment silently breaks. /version proves FT-TAK (not a stale static root).
for p in /Marti/api/tls/config /Marti/api/version /Marti/api/clientEndPoints /Marti/api/tls/profile/enrollment; do
  curl -s -o /dev/null -w "$p -> %{http_code}\n" --resolve tak.mattronix.nl:8446:127.0.0.1 "https://tak.mattronix.nl:8446$p"
done

# mTLS Marti + CoT served by FT-TAK (check SAN covers the hostname)
echo | openssl s_client -connect 127.0.0.1:8443 -servername tak.mattronix.nl 2>/dev/null | openssl x509 -noout -ext subjectAltName
echo | openssl s_client -connect 127.0.0.1:8089 2>/dev/null | openssl x509 -noout -subject
```

## Troubleshooting

- **Browser still shows the old server after cutover.** Server-side is correct if
  `curl … https://tak.mattronix.nl/` returns the FT-TAK `<title>`. A stale view is
  client/edge cache: hard-refresh (Cmd/Ctrl+Shift+R), clear site data, and purge any
  CDN (Cloudflare) cache. FT-TAK serves `index.html` with `Cache-Control: no-cache`.
- **iTAK rejects the TLS handshake on 8443/8089.** The server cert SAN must include
  the exact name the device dials — set `FtTak__BaseHostname` to that name and
  recreate the server cert (delete `./.data/pki/server.pfx`, restart).
