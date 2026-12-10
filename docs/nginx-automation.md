# nginx Certificate Automation via the CA-Manager API

> English | [简体中文](nginx-automation.zh-CN.md)

Let nginx servers **request, deploy and renew TLS certificates automatically** through the
CA-Manager REST API - no remote desktop, no manual certreq. Companion script:
`scripts/nginx-cert-automation.sh` (~150 lines of bash, only needs curl / unzip / openssl).

## How it works

```
nginx server                         CA-Manager (on the CA server)
────────────────                     ──────────────────────────
1. POST /api/automation/certificate  ──►  key pair generated + submitted (issued immediately)
   (Bearer cam_ token auth)          ◄──  requestId + PFX (response)
2. POST /api/certificates/{rid}/kit  ──►  ZIP deployment kit (cer/pem/key/req/inf)
   (with the submission PFX password)◄──  private key retained on the server (DPAPI),
                                          downloadable repeatedly
3. install .pem/.key → nginx -t → reload (zero downtime)
4. every later run: check expiry ──► POST /api/automation/renew near expiry (re-key by old
   serial, same subject/SAN/template) ──► back to step 2
```

- **Renewal** re-keys by the old certificate's serial number: the replacement keeps the same
  subject/SAN/template; the old certificate is kept (revoke it manually if needed)
- The private key vault is **retained** on the server (DPAPI-encrypted) - the kit can be
  rebuilt any time, so machine reinstalls never lose the key
- Every step is audited under the token's name

## One-time preparation

1. **Create a token** (CA-Manager admin): Users page → API Tokens → one per machine
   (Operator level, 1-year validity, plaintext shown once)
2. **On the nginx server**, store the token and install the script:

```bash
mkdir -p /etc/ca-manager && chmod 700 /etc/ca-manager
install -m 600 /dev/null /etc/ca-manager/token    # paste the cam_... token
curl -O https://your-repo/raw/main/scripts/nginx-cert-automation.sh
install -m 700 nginx-cert-automation.sh /usr/local/bin/
```

## Usage

```bash
nginx-cert-automation.sh \
    --api https://ca-manager.corp.local:8443 \
    --cn www.example.com \
    --san www.example.com --san 10.0.0.5 \
    [--template WebServer] [--key-alg RSA2048] [--days 30] [--dry-run]
```

| Option | Default | Purpose |
|--------|---------|---------|
| `--api` | required | CA-Manager base URL |
| `--cn` | required | certificate common name (CN) |
| `--san` | none | additional SANs (repeatable: DNS names or IPs) |
| `--template` | WebServer | CA template name |
| `--key-alg` | RSA2048 | RSA2048 / RSA4096 / ECDSA_P256 |
| `--days` | 30 | renew only when the deployed certificate is within N days of expiry |
| `--state-dir` | /etc/ca-manager | state dir (requestId / PFX password / CA certificate) |
| `--cert-dir` | /etc/nginx/ssl | nginx certificate install directory |
| `--reload-cmd` | nginx -s reload | reload command |
| `--dry-run` | — | everything except writing nginx files and reloading |

> **Template requirement**: nginx automation needs a **"Supply in the request"** subject
> template (e.g. a copy of WebServer). AD-built-subject templates (like User) ignore the
> requested CN/SAN and issue under the requester's own AD identity - the script extracts
> the kit by extension and renames on install, but the SAN will not be present.

**The script automatically**: requests (first run) or re-keys by serial (near expiry) →
polls issuance → downloads the ZIP kit → installs `.pem`/`.key`/`fullchain` → `nginx -t` →
reload. State files (requestId, PFX password) live in the state dir (chmod 700/600).

## nginx configuration

```nginx
server {
    listen 443 ssl;
    server_name www.example.com;

    ssl_certificate     /etc/nginx/ssl/www.example.com-fullchain.pem;  # leaf + CA chain
    ssl_certificate_key /etc/nginx/ssl/www.example.com.key;             # PKCS#8 PEM (unencrypted, chmod 600)
}
```

## Scheduled renewal

```bash
echo '0 3 1 * * root /usr/local/bin/nginx-cert-automation.sh --api https://ca-manager.corp.local:8443 --cn www.example.com --san www.example.com >/var/log/nginx-cert.log 2>&1' > /etc/cron.d/ca-manager-cert
```

Runs monthly on the 1st at 03:00: exits immediately when not due, renews + reloads when
within the threshold. A 30-day threshold with a monthly schedule is a solid baseline.

## Security notes

- Token file and state dir **600/700**; revoke a leaked token immediately (Users → API Tokens)
- One token per machine; revoke it when the machine is decommissioned
- `.key` is an unencrypted PEM - install directory 600; the ZIP's PFX is protected by the
  submission password
- After renewal the old certificate is **kept** - revoke it manually when needed
- The template must grant Read+Enroll to the CA-Manager service account (otherwise requests
  are denied by policy - see the deployment guide)

## Troubleshooting

| Symptom | Cause |
|---------|-------|
| HTTP 401 invalid or expired API token | wrong / expired / revoked token |
| HTTP 403 | insufficient token role |
| disposition 2 (denied) | service account lacks Read+Enroll on the template, or the template is not enabled on the CA |
| kit download 400 "escrowed private key, please provide the password" | normal - the script sends the PFX password automatically; supply it when calling by hand |
| nginx -t fails | check the cert/key paths and formats (the script keeps the old configuration on failure) |

## Related documents

- [API docs page](../README.md) (built-in `/apidocs` page covers every endpoint)
- [Automation API overview](operations.md#machine-automation-api-tokens)
- [Operations guide](operations.md)
