# CA-Manager Operations Guide

> English | [简体中文](operations.zh-CN.md)

## Roles & Permissions

| Role | Can do |
|------|--------|
| User (Viewer) | Submit certificate requests (approval required), generate PGP key pairs; sees **only their own** certificates, requests and dashboard statistics |
| Operator | Sees everything globally + issue / deny / resubmit requests, submit CSRs (immediate), revoke / unrevoke, publish CRLs, **approve/reject viewer requests** |
| Auditor | Sees everything globally (certificates, queues, CRL, **audit log**) but performs **no actions** |
| Administrator | Sees everything globally + change CRL periods, enable/disable templates, manage users, notification & LDAP settings |

Data visibility is enforced server-side: viewers can only open certificates originating from their own approved submissions (403 otherwise); the dashboard shows their personal footprint.

Account sources: local accounts (managed here) and AD domain accounts (LDAP bind verification).
Domain role mapping: matched against `memberOf` at login via the `ldap.adminGroup` / `ldap.operatorGroup` settings (both **empty by default** — designed for PAM-managed environments where Domain Admin passwords are not known; unmapped domain users get Viewer with request rights). Recommended: create dedicated groups, e.g. `CA-Manager-Admins` and `CA-Manager-Operators`, and set them in `ldap.adminGroup` / `ldap.operatorGroup`. The local `admin` account stays as the emergency fallback.
Configure on the **Users** page → "AD Directory Integration" card (enable login, domain controller, NetBIOS domain, role-mapping groups, unmapped-user policy).

## Approval Workflow (viewer submissions)

Certificate requests submitted by Viewers (both paste-CSR and self-service generation) do **not** go to the CA directly:

1. The request lands in the **Approvals** queue (`/approvals`). Self-service private keys are escrowed **encrypted with the submitter's own PFX password** (AES-256-GCM) — the server never holds the plaintext.
2. An Operator/Administrator approves (the request is then submitted to the CA) or rejects (escrowed key material is wiped).
3. Once issued, the submitter downloads a **PFX one time** using the password chosen at submission; the escrowed key is wiped immediately after. Alternatively, the same dialog offers a **ZIP deployment kit**: certificate (cer/pem), private key (key), PFX, the original CSR (req) and a synthesized certreq INF — the ZIP consumes the same one-time escrow as the PFX download. Paste-CSR requests (private key on the requester's machine) get a slimmed ZIP with cer/pem/req/inf only.

Operator/admin submissions (and the automation API) use a **retained key vault** instead: the generated private key is escrowed DPAPI-encrypted on the server and kept, so the **certificate detail page** offers the same ZIP kit repeatedly (enter the submission PFX password to include the private key/PFX). Their immediate PFX download at submission time works as before.
4. Every step (submission / approval / rejection / download) is audited, and approvers receive an optional SMTP notification.

## Web ↔ certutil Equivalents

| Web action | Equivalent command |
|------------|--------------------|
| Certificate list / filters | `certutil -view -restrict "..."` |
| Revoke | `certutil -revoke <serial> <reason>` |
| Issue pending | `certutil -resubmit <RequestId>` |
| Deny | `certutil -deny <RequestId>` |
| Publish CRL | `certutil -CRL` / `certutil -CRL delta` |
| Submit CSR | `certreq -submit -attrib "CertificateTemplate:X"` |
| Template enable/disable | CA properties → policy module Templates list |

## Revocation Notes

- Revocation is irreversible except for `certificateHold`; it takes effect network-wide once the new CRL is published (next update time is on the "CA & CRL" page)
- `certificateHold` can be undone (the certificate becomes valid immediately); re-revoke with a permanent reason once you are sure, avoid long-term holds
- Dangerous-action confirmation: the full serial number must be typed into the dialog
- **Expired certificates**: the certificate list has an *Expired* status filter (issued, past NotAfter, not yet revoked). Tick rows and use **Batch revoke**: the selection is kept across pages, one reason applies to all (certificateHold is not offered), and one batch takes at most 2000 certificates. There is no per-certificate serial prompt — the selection itself is the review step; each serial is then processed against the CA and the summary reports the number revoked and every per-serial failure (e.g. an already-revoked certificate)
- **Whole backlogs**: the same endpoint (`POST /api/certificates/batch-revoke`) also accepts `target: "expired"`, which revokes *every* issued-but-expired certificate that was never revoked without a selection — API only, no exclusions. Review the *Expired* list first: expired system certificates (DomainController, CAExchange, KRA…) are normally left alone rather than revoked
- **Pagination is real server-side paging** — the list stays responsive with 3000+ certificates; use filters instead of scrolling through everything

## CRL Period

Changes take effect at the next publication. Delta CRL period 0 disables Delta CRLs. All changes are audited.

## Audit

Recorded: logins (including failures) / logout / password changes / revocations (one entry per certificate, also inside a batch) / unrevokes / issue and resubmit (resubmit is logged as issue) / denials / CSR and self-service submissions / approval submissions, approvals, rejections, PFX and PGP one-time downloads / CRL publications / CRL period changes / template enable-disable / user create, update, delete / PGP generation and PGP record status / inventory import, sync, status and metadata / API token creation and revocation / automation API requests and renewals / test mails and daily notification scans.
Not recorded: changes to the listener configuration (HTTP/HTTPS mode, ports, certificate) — check the Windows event log for the restart that follows such a change.
Fields: time, user, source IP, action, object type, object, parameter summary, result. Filterable queries and CSV export.

## Machine Automation (API Tokens)

Web servers can request and renew certificates through the REST API without a browser login.

**Setup (admin, Users page → "API Tokens" tab):**
1. Create one token per machine (name it after the machine/purpose)
2. Copy the plaintext token immediately - it is shown only once and stored hashed
3. Tokens are Operator-level (immediate issuance, no approval) and expire after 1 year

**API endpoints** (Bearer authentication, JSON):

| Endpoint | Purpose |
|----------|---------|
| `POST /api/automation/certificate` | Request a new certificate (CN/SAN/key algorithm/template/PFX password) - returns the PFX on issuance |
| `POST /api/automation/renew` | Re-key renewal: reads the old certificate (by serial number) and issues a replacement with the same subject/SAN/template. Old certificate is kept |
| `GET /api/automation/status/{requestId}` | Check request status |

See `scripts/api-example.ps1` in the repository for a complete Windows example
(request + PFX import into `LocalMachine\My`). The built-in **API Docs** page
(`/apidocs`) documents the **complete REST surface** — every endpoint grouped by
feature with the roles allowed to call it, query parameters, request bodies and
response examples — and carries copy-paste examples for curl / PHP / Java / PowerShell.

For **nginx** servers, `scripts/nginx-cert-automation.sh` + the
[nginx automation guide](nginx-automation.md) automate request → deploy →
zero-downtime reload → scheduled renewal end to end.

Access rules:

- The three automation endpoints issue immediately, so they answer **403 to Viewer and Auditor sessions**; they accept an API token or an Operator/Admin session
- A token acts as **Operator on every endpoint that allows Operator** — certificate and batch revocation, approvals, CRL publication, inventory sync, … Hand out tokens only to machines that may do all of that, one per machine
- Endpoints restricted to Admin (users, tokens, notification and listener settings) or to Admin/Auditor (audit log) answer 403 for tokens
- Audited actions performed with a token are recorded under `token:<name>`; the token itself never appears in logs. Revoke the token from the same tab when a machine is decommissioned

## Asset Inventory

The **Inventory** page (`/inventory`) is a unified tracking list for everything the CA world touches:

| Item type | Origin |
|-----------|--------|
| Certificate (x509) | Synced from CA-issued certificates (`Sync` button, idempotent — matches approval owners where possible) |
| PGP | Tracking record created with every PGP key generation (only metadata — never key material) |
| Imported | Third-party certificates pasted as PEM/Base64 (public part only) |

Per item: owner, assigned-to, notes, lifecycle status (`active / expired / revoked / retired`) — `expired` is computed automatically from the expiry date, and the **status filters follow the displayed status** (a row stored active but past its expiry counts as *expired*, not *active*). The list is **paged server-side** (default 50 rows, up to 200 per page) and stays fast with thousands of rows; the CSV export always covers the full filtered set regardless of paging. Viewers see only their own rows; operators/admins see everything. Use it to answer "which machine still runs which certificate — and who owns the PGP key for this file share?".

## OCSP Online Responder Monitoring

The **System** page (`/system`) shows an OCSP health card (admin only), read live from the Windows Online Responder via the OCSPAdmin COM interface:

- Responder service status (`OCSPSvc`): Running / stopped / not installed
- Each revocation configuration: CA name, hash algorithm, signing certificate issuer & expiry
- Alerts: responder not running, **no revocation configurations defined**, signing certificate expiring ≤ 30 days, revocation data older than 2 days, non-empty `ErrorInformation`

The daily digest email includes the same OCSP health section. Deploying the responder role itself (install ADCS-Online-Cert, create the revocation configuration in `ocsp.msc`) is a server-side task outside this app — once a configuration exists, monitoring picks it up automatically.

## Emergency Admin Password Reset

If the admin password is lost, run from the publish folder on the server (no .NET needed, the self-contained exe handles it; the service may stay running):

```powershell
.\CaMgr.Api.exe reset-admin           # generates a temporary password, forces change at next login
.\CaMgr.Api.exe reset-admin "New#12345678"   # or set a specific one (min 8 chars)
```

## Service Operations

```powershell
Restart-Service CA-Manager      # restart (after config changes)
Get-EventLog -LogName Application -Source "CA-Manager" -Newest 20   # app log (Windows event log + file log)
```

Logs also go to the Windows event log; debug-level entries include COM failure details (HRESULT).

## Database Maintenance

`publish\data\camgr.db` (SQLite). When the audit log grows large, export/archive and prune old records manually (no auto-pruning in the current version).

## Security Baseline

1. Enable HTTPS in production, certificate issued by the local CA
2. Restrict firewall sources to the admin network
3. Once domain role mapping is configured, disable surplus local accounts
4. Export the audit log for archiving regularly
5. Delete `initial-admin-password.txt` after first login

## Email Notifications (SMTP)

Admin → "Notifications" page. Supports intranet anonymous relay and encrypted connections (plain / STARTTLS 587 / implicit SSL 465).

- **Fixed recipients**: receive the daily digest (six event types: expiring certs / CA cert expiry / CRL status / pending backlog / **inventory expiry (PGP & imported)** / **OCSP health**)
- **Requester notices**: when enabled, the requester e-mail address (submitted with the certificate request) of expiring certificates receives a personal list; machine accounts / certs without e-mail are skipped automatically
- **Schedule**: daily at 08:00 by default, at most one digest per day; "Run scan now" triggers immediately
- **Test**: save the config, use "Send test mail" to verify the path, then rely on the scheduler
