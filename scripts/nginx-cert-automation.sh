#!/usr/bin/env bash
# =============================================================================
# nginx-cert-automation.sh — CA-Manager API certificate automation for nginx
#
# Requests (or renews) a TLS certificate from CA-Manager via the REST API,
# downloads the deployment kit and installs it into nginx with zero-downtime reload.
#
# Requirements on this machine: curl, unzip, openssl (all standard on most distros)
#
# First-time setup:
#   1. CA-Manager admin: Users page -> API Tokens -> create one token per machine
#      (Operator level, 1-year validity, shown once).
#   2. Store the token + settings (example, run as root):
#        install -m 600 /dev/null /etc/ca-manager/token   # paste the cam_... token
#
# Usage:
#   nginx-cert-automation.sh --api https://ca-manager.corp.local:8443 \
#       --cn www.example.com --san san2.example.com --san 10.0.0.5 \
#       [--template WebServer] [--key-alg RSA2048] [--days 30] [--dry-run]
#
#   - first run: requests a new certificate, downloads the kit, installs, reloads
#   - later runs: renews automatically when the deployed certificate is within
#     --days (default 30) of expiry
#   - --dry-run: everything except writing nginx files and reloading
#
# Scheduling (monthly safety net, renews only when due):
#   echo '0 3 1 * * root /usr/local/bin/nginx-cert-automation.sh --api ... --cn ... >/var/log/nginx-cert.log 2>&1' \
#       > /etc/cron.d/ca-manager-cert
# =============================================================================
set -euo pipefail

API=""; TOKEN_FILE="/etc/ca-manager/token"; CN=""; SAN=()
TEMPLATE="WebServer"; KEYALG="RSA2048"
STATE_DIR="/etc/ca-manager"; NGX_CERT_DIR="/etc/nginx/ssl"
NGX_RELOAD="nginx -s reload"
DAYS=30; DRY_RUN=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --api) API="$2"; shift 2;;
        --token-file) TOKEN_FILE="$2"; shift 2;;
        --cn) CN="$2"; shift 2;;
        --san) SAN+=("$2"); shift 2;;
        --template) TEMPLATE="$2"; shift 2;;
        --key-alg) KEYALG="$2"; shift 2;;
        --days) DAYS="$2"; shift 2;;
        --state-dir) STATE_DIR="$2"; shift 2;;
        --cert-dir) NGX_CERT_DIR="$2"; shift 2;;
        --reload-cmd) NGX_RELOAD="$2"; shift 2;;
        --dry-run) DRY_RUN=1; shift;;
        *) echo "unknown option: $1"; exit 2;;
    esac
done

[[ -n "$API" && -n "$CN" ]] || { echo "usage: --api and --cn are required"; exit 2; }
[[ -r "$TOKEN_FILE" ]] || { echo "token file missing: $TOKEN_FILE"; exit 2; }
TOKEN=$(tr -d ' \r\n' < "$TOKEN_FILE")

CERT_PEM="$NGX_CERT_DIR/$CN.pem"          # leaf certificate (PEM)
CERT_KEY="$NGX_CERT_DIR/$CN.key"          # unencrypted PKCS#8 key (PEM)
CERT_CHAIN="$NGX_CERT_DIR/$CN-fullchain.pem"
STATE="$STATE_DIR/$CN.request-id"
CA_CER="$STATE_DIR/ca.cer"
PFXPW_FILE="$STATE_DIR/$CN.pfxpw"

log() { echo "[$(date '+%F %T')] $*"; }
die() { log "ERROR: $*"; exit 1; }

# authenticated POST returning the raw body; fails loudly
api_post() { # $1=path $2=json-body $3=output-file
    curl -sS -k -X POST -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
         -d "$2" "$API$1" -o "$3" || die "API call failed: $1"
}
api_get() { curl -sS -k -H "Authorization: Bearer $TOKEN" "$API$1"; }

# JSON field extraction (single-line responses; strings and numbers)
json_str() { sed -nE "s/.*\"$1\"[[:space:]]*:[[:space:]]*\"([^\"]*)\".*/\1/p" | head -1; }
json_num() { sed -nE "s/.*\"$1\"[[:space:]]*:[[:space:]]*(-?[0-9]+).*/\1/p" | head -1; }

log "=== CA-Manager certificate automation for $CN ==="

# ---------- 1. current state ----------
CURRENT_SERIAL=""
if [[ -r "$CERT_PEM" ]]; then
    CURRENT_SERIAL=$(openssl x509 -in "$CERT_PEM" -noout -serial 2>/dev/null | cut -d= -f2 | tr 'a-f' 'A-F')
fi

# expiry check on the deployed certificate
if [[ -r "$CERT_PEM" ]]; then
    END_EPOCH=$(openssl x509 -in "$CERT_PEM" -noout -enddate | cut -d= -f2 | xargs -I{} date -d "{}" +%s)
    DAYS_LEFT=$(( (END_EPOCH - $(date +%s)) / 86400 ))
    log "deployed certificate expires in $DAYS_LEFT days (threshold $DAYS)"
    if (( DAYS_LEFT >= DAYS )); then
        log "not due for renewal - nothing to do"
        exit 0
    fi
    [[ -n "$CURRENT_SERIAL" ]] || die "deployed certificate exists but has no serial - cannot renew"
fi

mkdir -p "$STATE_DIR" "$NGX_CERT_DIR"
chmod 700 "$STATE_DIR"

# per-certificate PFX password: generated on first use, kept in the state dir
if [[ ! -s "$PFXPW_FILE" ]]; then
    openssl rand -hex 12 > "$PFXPW_FILE"
    chmod 600 "$PFXPW_FILE"
fi
PFX_PW=$(cat "$PFXPW_FILE")

# ---------- 2. request or renew ----------
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT

if [[ -n "$CURRENT_SERIAL" ]]; then
    log "renewing certificate (old serial $CURRENT_SERIAL)"
    BODY=$(printf '{"serialNumber":"%s","pfxPassword":"%s"}' "$CURRENT_SERIAL" "$PFX_PW")
    api_post "/api/automation/renew" "$BODY" "$TMP/renew.json"
    RID=$(json_num requestId < "$TMP/renew.json")
else
    log "requesting a new certificate"
    SAN_JSON=""
    for s in "${SAN[@]}"; do SAN_JSON+="\"$s\","; done
    SAN_JSON=${SAN_JSON%,}
    BODY=$(printf '{"commonName":"%s","san":[%s],"keyAlgorithm":"%s","template":"%s","pfxPassword":"%s"}' \
        "$CN" "$SAN_JSON" "$KEYALG" "$TEMPLATE" "$PFX_PW")
    api_post "/api/automation/certificate" "$BODY" "$TMP/req.json"
    RID=$(json_num requestId < "$TMP/req.json")
fi

[[ -n "$RID" && "$RID" != "0" ]] || die "no requestId in the API response: $(head -c 120 "$TMP/req.json" 2>/dev/null || head -c 120 "$TMP/renew.json" 2>/dev/null)"
echo "$RID" > "$STATE"
log "request id: $RID"

# ---------- 3. wait for issuance (only when the CA did not issue immediately) ----------
DISP=0
if [[ -s "$TMP/req.json" ]]; then DISP=$(json_num disposition < "$TMP/req.json" || echo 0); fi
if [[ -s "$TMP/renew.json" ]]; then DISP=$(json_num disposition < "$TMP/renew.json" || echo 0); fi
if [[ "$DISP" != "3" && "$DISP" != "4" ]]; then
    log "waiting for the CA to issue (disposition $DISP)..."
    for i in $(seq 1 30); do
        sleep 10
        api_get "/api/automation/status/$RID" > "$TMP/status.json"
        ST=$(json_str status < "$TMP/status.json")
        log "  status: $ST"
        [[ "$ST" == "issued" ]] && DISP=3 && break
        [[ "$ST" == "denied" || "$ST" == "failed" ]] && die "CA $ST the request - check the Requests page"
    done
    [[ "$DISP" == "3" ]] || die "not issued within 5 minutes"
fi
log "certificate issued"

# ---------- 4. download the deployment kit (cer/pem/key/pfx/req/inf) ----------
api_post "/api/certificates/$RID/kit" "{\"password\":\"$PFX_PW\"}" "$TMP/kit.zip"
[[ $(head -c 2 "$TMP/kit.zip") == "PK" ]] || die "kit download failed: $(head -c 120 "$TMP/kit.zip")"
unzip -j -o "$TMP/kit.zip" -d "$TMP" >/dev/null
# kit entries are named after the certificate's own CN (AD-built-subject templates may
# issue under a different name than requested) - locate them by extension instead
PEM_SRC=$(ls "$TMP"/*.pem 2>/dev/null | head -1 || true)
KEY_SRC=$(ls "$TMP"/*.key 2>/dev/null | head -1 || true)
[[ -n "$PEM_SRC" && -n "$KEY_SRC" ]] || die "kit is missing .key/.pem - was the private key escrowed (template with Supply-in-the-request required for self-service kits)?"
log "kit downloaded and extracted"

# ---------- 5. install into nginx ----------
chmod 600 "$KEY_SRC"
if (( DRY_RUN )); then
    log "DRY-RUN: would install $CN.pem/.key/fullchain into $NGX_CERT_DIR and reload nginx"
    exit 0
fi
install -m 644 "$PEM_SRC" "$CERT_PEM"
install -m 600 "$KEY_SRC" "$CERT_KEY"

# full chain for ssl_certificate: leaf + issuing CA certificate (fetched once)
if [[ ! -s "$CA_CER" ]]; then
    api_get "/api/ca/certificate?format=cer" > "$CA_CER"
    chmod 644 "$CA_CER"
fi
cat "$CERT_PEM" "$CA_CER" > "$CERT_CHAIN"
chmod 644 "$CERT_CHAIN"
log "installed: $CERT_CHAIN + $CERT_KEY"

# ---------- 6. validate and reload ----------
if command -v nginx >/dev/null 2>&1; then
    nginx -t || die "nginx -t failed - keeping the old configuration"
    $NGX_RELOAD
    log "nginx reloaded"
else
    log "nginx not found on PATH - install the files and reload manually"
fi

log "=== done: $CN deployed (request $RID) ==="
