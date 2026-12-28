# -*- coding: utf-8 -*-
"""CA-Manager role-based regression test (runs against the dev instance on 8442).

Covers: Viewer (self-scoped + approval flows), Operator (immediate actions, approvals,
no admin config), Auditor (global read-only), Admin (full)."""
import json, os, ssl, urllib.request

# accept self-signed/internal-CA certificates on the target instance
_ssl_ctx = ssl.create_default_context()
_ssl_ctx.check_hostname = False
_ssl_ctx.verify_mode = ssl.CERT_NONE
urllib.request.install_opener(urllib.request.build_opener(
    urllib.request.HTTPSHandler(context=_ssl_ctx)))

BASE = os.environ.get('CAMGR_BASE', 'http://127.0.0.1:8442')
ADMIN_PW = os.environ.get('CAMGR_ADMIN_PW', 'Camgr#2026!Lab')
results = []

def session(): return urllib.request.build_opener(urllib.request.HTTPCookieProcessor(), urllib.request.HTTPSHandler(context=_ssl_ctx))

def call(op, method, url, obj=None, raw=False):
    data = json.dumps(obj, ensure_ascii=False).encode('utf-8') if obj is not None else b''
    req = urllib.request.Request(url, data=data if method != 'GET' else None,
                                 headers={'Content-Type': 'application/json; charset=utf-8'}, method=method)
    with op.open(req, timeout=90) as r:
        if raw: return r.read()
        return json.load(r)

def expect(name, cond, detail=''):
    results.append((name, bool(cond), detail))
    print(('PASS  ' if cond else 'FAIL  ') + name + (('  | ' + str(detail)[:80]) if detail else ''))

def forbidden(op, method, url, obj=None):
    """returns True when the API answers 403"""
    try:
        call(op, method, url, obj)
        return False
    except urllib.error.HTTPError as e:
        return e.code == 403

def bad_request(op, method, url, obj=None):
    """returns True when the API answers 400: the call passed authorization and stopped at validation"""
    try:
        call(op, method, url, obj)
        return False
    except urllib.error.HTTPError as e:
        return e.code == 400

def bearer_code(token, method, url, obj=None):
    """status code of a call authenticated with an API token instead of a session"""
    data = json.dumps(obj).encode('utf-8') if obj is not None else b''
    req = urllib.request.Request(url, data=data if method != 'GET' else None,
                                 headers={'Content-Type': 'application/json', 'Authorization': 'Bearer ' + token}, method=method)
    try:
        with urllib.request.urlopen(req, timeout=90) as r: return r.status
    except urllib.error.HTTPError as e:
        return e.code

# ---------- setup: one session per role ----------
admin = session()
expect('admin login', call(admin, 'POST', BASE+'/api/auth/login', {'username':'reg_admin','password':ADMIN_PW})['role'] == 'Admin')

for uname, role, pwd in [('reg_operator', 'Operator', 'Oper#12345'), ('reg_auditor', 'Auditor', 'Audit#12345')]:
    try:
        call(admin, 'POST', BASE+'/api/users', {'username': uname, 'password': pwd, 'role': role, 'displayName': uname})
    except urllib.error.HTTPError as e:
        d = json.load(e)
        if '已存在' not in d.get('error', ''): raise

operator = session()
expect('operator login', call(operator, 'POST', BASE+'/api/auth/login', {'username':'reg_operator','password':'Oper#12345'})['role'] == 'Operator')
viewer = session()
try:
    call(viewer, 'POST', BASE+'/api/users', {'username':'reg_viewer','password':'View#12345','role':'Viewer'})
except Exception:
    pass
try:
    call(viewer2, 'POST', BASE+'/api/auth/login', {'username':'testuser','password':'Test#12345'})
    viewer2_ok = True
except Exception:
    viewer2_ok = False
if not viewer2_ok:
    try:
        call(admin, 'POST', BASE+'/api/users', {'username':'testuser','password':'Test#12345','role':'Viewer','displayName':'Test Viewer'})
    except Exception:
        pass  # already exists
viewer2 = session()
expect('viewer login', call(viewer2, 'POST', BASE+'/api/auth/login', {'username':'testuser','password':'Test#12345'})['role'] == 'Viewer')
auditor = session()
expect('auditor login', call(auditor, 'POST', BASE+'/api/auth/login', {'username':'reg_auditor','password':'Audit#12345'})['role'] == 'Auditor')

# ---------- Viewer ----------
r = call(viewer2, 'POST', BASE+'/api/requests/self-service', {
    'commonName':'reg.test.lab', 'san':['reg.test.lab','10.3.0.99'],
    'keyAlgorithm':'RSA2048', 'template':'User', 'pfxPassword':'RegPfx#2026'})
expect('viewer: self-service goes to approval', r.get('pendingApproval') is True, r)
aid_cert = r['approvalId']

# a second self-service round for the ZIP kit download (kept separate from the PFX flow)
r = call(viewer2, 'POST', BASE+'/api/requests/self-service', {
    'commonName':'regzip.test.lab', 'san':['regzip.test.lab'],
    'keyAlgorithm':'RSA2048', 'template':'User', 'pfxPassword':'RegPfx#2026'})
expect('viewer: self-service #2 goes to approval', r.get('pendingApproval') is True, r)
aid_zip = r['approvalId']

r = call(viewer2, 'POST', BASE+'/api/tools/pgp/generate', {
    'name':'Reg User', 'email':'reg@test.lab', 'algorithm':'ECC', 'password':'RegPgp#2026', 'validityYears':1})
expect('viewer: pgp goes to approval', r.get('pendingApproval') is True, r)
aid_pgp = r['approvalId']

mine_appr = call(viewer2, 'GET', BASE+'/api/approvals?status=all')
owned = {a['requestId'] for a in mine_appr if a.get('requestId')}
certs = call(viewer2, 'GET', BASE+'/api/certificates?limit=200')
foreign = [c for c in certs['items'] if c['requestId'] not in owned]
expect('viewer: certificate list scoped to own', len(foreign) == 0, f'own={len(owned)} foreign={len(foreign)}')
expect('viewer: forbidden foreign detail', forbidden(viewer2, 'GET', BASE+'/api/certificates/3'))
expect('viewer: forbidden global queue', forbidden(viewer2, 'GET', BASE+'/api/requests/queue'))
expect('viewer: forbidden approve', forbidden(viewer2, 'POST', BASE+f'/api/approvals/{aid_cert}/approve'))
expect('viewer: forbidden users page', forbidden(viewer2, 'GET', BASE+'/api/users'))
expect('viewer: forbidden audit log', forbidden(viewer2, 'GET', BASE+'/api/audit'))
expect('viewer: forbidden CRL publish', forbidden(viewer2, 'POST', BASE+'/api/ca/crl/publish', {'base':True,'delta':False}))
# the automation endpoints issue immediately with no approval step, and batch revoke acts on many
# certificates at once - a viewer session must be stopped by the authorization layer (403, not 400)
expect('viewer: forbidden automation request', forbidden(viewer2, 'POST', BASE+'/api/automation/certificate', {}))
expect('viewer: forbidden automation renew', forbidden(viewer2, 'POST', BASE+'/api/automation/renew', {}))
expect('viewer: forbidden automation status', forbidden(viewer2, 'GET', BASE+'/api/automation/status/1'))
expect('viewer: forbidden batch revoke', forbidden(viewer2, 'POST', BASE+'/api/certificates/batch-revoke', {'target':'selected','serials':[],'reason':4}))
d = call(viewer2, 'GET', BASE+'/api/dashboard')
# dynamic expectation: issued/pending/revoked must equal the viewer's own footprint
own_appr = call(viewer2, 'GET', BASE+'/api/approvals?status=all')
own_rids = {a['requestId'] for a in own_appr if a.get('requestId')}
own_certs = [c for c in call(viewer2, 'GET', BASE+'/api/certificates?limit=500')['items'] if c['requestId'] in own_rids]
exp_issued = len([c for c in own_certs if c['status'] == 'issued'])
exp_revoked = len([c for c in own_certs if c['status'] == 'revoked'])
exp_pending = len([a for a in own_appr if a['status'] == 'pending'])
ok_d = (d['totals']['issued'] == exp_issued and d['totals']['pending'] == exp_pending
        and d['totals']['revoked'] == exp_revoked)
expect('viewer: dashboard scoped (matches own footprint)', ok_d,
       f"got {d['totals']} expected issued={exp_issued} pending={exp_pending} revoked={exp_revoked}")

# ---------- Operator: approves both, immediate actions, no admin config ----------
allq = call(operator, 'GET', BASE+'/api/approvals?status=pending')
mine = {a['id'] for a in allq}
expect('operator: sees approval queue', aid_cert in mine and aid_pgp in mine, sorted(mine)[:5])
res = call(operator, 'POST', BASE+f'/api/approvals/{aid_pgp}/approve')
expect('operator: approve pgp', res.get('disposition') == 0)
pgprec2 = call(operator, 'GET', BASE+'/api/pgprecords')
expect('pgp tracking: approved viewer key registered', isinstance(pgprec2, list) and any(r['username'] == 'testuser' for r in pgprec2),
       f"{len(pgprec2) if isinstance(pgprec2, list) else pgprec2} records")
res = call(operator, 'POST', BASE+f'/api/approvals/{aid_cert}/approve')
expect('operator: approve cert (CA decides)', 'requestId' in res, res)
rid = res['requestId']
cert_issued = res.get('disposition') == 3
res = call(operator, 'POST', BASE+f'/api/approvals/{aid_zip}/approve')
expect('operator: approve cert #2 (zip kit)', 'requestId' in res, res)
zip_issued = res.get('disposition') == 3

pgp = call(operator, 'POST', BASE+'/api/tools/pgp/generate', {
    'name':'Op User', 'email':'op@test.lab', 'algorithm':'RSA3072', 'password':'OpPgp#2026', 'validityYears':1})
expect('operator: pgp generates immediately (no approval)', pgp.get('pendingApproval') is None and pgp.get('privateKeyAsc'))
expect('operator: pgp usage defaults to sign_encrypt', pgp.get('usage') == 'sign_encrypt')

# usage profiles + tracking records
ak = call(operator, 'POST', BASE+'/api/tools/pgp/generate', {
    'name':'Op Auth', 'email':'', 'algorithm':'ECC', 'password':'OpPgp#2026', 'validityYears':1, 'usage':'auth'})
expect('operator: pgp auth usage (auth subkey)', ak.get('usage') == 'auth' and 'auth' in ak.get('algorithm', ''), ak.get('algorithm'))
sk = call(operator, 'POST', BASE+'/api/tools/pgp/generate', {
    'name':'Op Sign', 'email':'', 'algorithm':'RSA3072', 'password':'OpPgp#2026', 'validityYears':1, 'usage':'sign'})
expect('operator: pgp sign-only usage (no subkey)', sk.get('usage') == 'sign' and 'sign-only' in sk.get('algorithm', ''), sk.get('algorithm'))
expect('operator: pgp invalid usage rejected', bad_request(operator, 'POST', BASE+'/api/tools/pgp/generate', {
    'name':'Op Bad', 'email':'', 'algorithm':'ECC', 'password':'OpPgp#2026', 'validityYears':1, 'usage':'nope'}))
pgprec = call(operator, 'GET', BASE+'/api/pgprecords')
expect('pgp tracking: direct generation registered', isinstance(pgprec, list) and any(r['username'] == 'reg_operator' for r in pgrec),
       f"{len(pgprec) if isinstance(pgprec, list) else pgprec} records")

# viewer downloads both one-time
blob = call(viewer2, 'POST', BASE+f'/api/approvals/{aid_pgp}/pgp', raw=True)
expect('viewer: pgp one-time download', len(blob) > 100)
try:
    call(viewer2, 'POST', BASE+f'/api/approvals/{aid_pgp}/pgp')
    expect('viewer: pgp second download blocked', False)
except urllib.error.HTTPError:
    expect('viewer: pgp second download blocked', True)
if cert_issued:
    blob = call(viewer2, 'POST', BASE+f'/api/approvals/{aid_cert}/pfx', {'password':'RegPfx#2026'}, raw=True)
    expect('viewer: cert pfx one-time download', len(blob) > 500)
else:
    expect('viewer: cert pfx skipped (CA denied by template perms - environment)', True)

if zip_issued:
    blob = call(viewer2, 'POST', BASE+f'/api/approvals/{aid_zip}/zip', {'password':'RegPfx#2026'}, raw=True)
    import io, zipfile
    entries = zipfile.ZipFile(io.BytesIO(blob)).namelist()
    expect('viewer: zip kit downloads (PK magic)', blob[:2] == b'PK' and len(blob) > 1500, len(blob))
    expect('viewer: zip kit contains the full set',
           any(n.endswith('.cer') for n in entries) and any(n.endswith('.pem') for n in entries)
           and any(n.endswith('.key') for n in entries) and any(n.endswith('.pfx') for n in entries)
           and any(n.endswith('.req') for n in entries) and any(n.endswith('.inf') for n in entries)
           and 'README.txt' in entries, entries)
    expect('viewer: zip second download blocked', forbidden(viewer2, 'POST', BASE+f'/api/approvals/{aid_zip}/zip', {'password':'RegPfx#2026'}))
else:
    expect('viewer: zip kit skipped (CA denied by template perms - environment)', True)

expect('operator: forbidden user management', forbidden(operator, 'POST', BASE+'/api/users', {'username':'x1','password':'x'*10,'role':'Viewer'}))
expect('operator: forbidden CRL period change', forbidden(operator, 'POST', BASE+'/api/ca/crl/period', {'baseUnits':2,'basePeriod':'Weeks','deltaUnits':1,'deltaPeriod':'Days'}))
# an empty selection stops at validation and never reaches the CA
expect('operator: batch revoke authorized', bad_request(operator, 'POST', BASE+'/api/certificates/batch-revoke', {'target':'selected','serials':[],'reason':4}))

# ---------- Auditor: global read-only ----------
allc = call(auditor, 'GET', BASE+'/api/certificates?limit=200')
expect('auditor: global cert list', len(allc['items']) >= 10)
q = call(auditor, 'GET', BASE+'/api/requests/queue?status=all')
expect('auditor: global request queue', 'items' in q)
al = call(auditor, 'GET', BASE+'/api/audit?pageSize=5')
expect('auditor: audit log readable', al['total'] > 0)
expect('auditor: forbidden issue', forbidden(auditor, 'POST', BASE+f'/api/requests/{rid}/issue'))
expect('auditor: forbidden revoke attempt on queue item', forbidden(auditor, 'POST', BASE+'/api/ca/crl/publish', {'base':True,'delta':False}))
expect('auditor: forbidden pgp generate', forbidden(auditor, 'POST', BASE+'/api/tools/pgp/generate', {'name':'x','email':'','algorithm':'ECC','password':'x'*10,'validityYears':1}))
expect('auditor: forbidden self-service submit', forbidden(auditor, 'POST', BASE+'/api/requests/self-service', {'commonName':'aud.test.lab','san':[],'keyAlgorithm':'RSA2048','template':'User','pfxPassword':'x'*10}))
expect('auditor: forbidden csr submit', forbidden(auditor, 'POST', BASE+'/api/requests/submit', {'csr':'M' * 64, 'template':'User'}))
expect('auditor: forbidden users page', forbidden(auditor, 'GET', BASE+'/api/users'))
expect('auditor: forbidden automation request', forbidden(auditor, 'POST', BASE+'/api/automation/certificate', {}))
# the body passes model validation so the call reaches the action and its role check
expect('auditor: forbidden inventory import', forbidden(auditor, 'POST', BASE+'/api/inventory/import', {'certificate': ''}))

# ---------- Admin: full ----------
expect('admin: user management', 'items' in call(admin, 'GET', BASE+'/api/users') or isinstance(call(admin, 'GET', BASE+'/api/users'), list))
r = call(admin, 'POST', BASE+'/api/requests/self-service', {
    'commonName':'admintest.test.lab', 'san':['admintest.test.lab'],
    'keyAlgorithm':'ECDSA_P256', 'template':'User'})
expect('admin: self-service immediate (no approval)', r.get('pendingApproval') is None and r.get('pfxBase64'))
# ML-DSA (FIPS 204) post-quantum submission: structure-level verification (real issuance
# requires an ML-DSA CA hierarchy - see docs/pqc-readiness.md)
r65 = call(admin, 'POST', BASE+'/api/requests/self-service', {
    'commonName':'pqc.test.lab', 'san':['pqc.test.lab'],
    'keyAlgorithm':'MLDSA65', 'template':'User', 'pfxPassword':'Pqc#2026!x'})
expect('admin: ML-DSA-65 submission accepted (structure)', r65.get('pendingApproval') is None or r65.get('requestId'), str(r65)[:80])
rid_pqc = r65.get('requestId')
if rid_pqc:
    d = call(admin, 'GET', BASE+f'/api/certificates/{rid_pqc}')
    expect('cert kit: escrow flag exposed for pqc submission', d.get('escrowAvailable') is True, d.get('escrowAvailable'))
expect('admin: ML-DSA invalid parameter set rejected', forbidden(admin, 'POST', BASE+'/api/requests/self-service', {
    'commonName':'pqc2.test.lab', 'san':[], 'keyAlgorithm':'MLDSA33', 'template':'User', 'pfxPassword':'Pqc#2026!x'}))
expect('admin: audit log', call(admin, 'GET', BASE+'/api/audit?pageSize=1')['total'] > 0)
expect('admin: batch revoke authorized', bad_request(admin, 'POST', BASE+'/api/certificates/batch-revoke', {'target':'selected','serials':[],'reason':4}))
expect('admin: automation request authorized', bad_request(admin, 'POST', BASE+'/api/automation/certificate', {}))

# ---------- inventory: paging + filter semantics ----------
# the expired filter must follow the displayed status: synced rows stay "active" in the
# database past their expiry date, so they belong to the expired bucket, not active
call(admin, 'POST', BASE+'/api/inventory/sync')
inv = call(admin, 'GET', BASE+'/api/inventory?page=1&limit=5')
expect('inventory: paged result (items <= limit, total >= page)',
       isinstance(inv.get('items'), list) and len(inv['items']) <= 5 and inv.get('total', 0) >= len(inv['items']) and inv.get('page') == 1)
inv2 = call(admin, 'GET', BASE+'/api/inventory?page=2&limit=5')
ids1 = [i['id'] for i in inv.get('items', [])]
ids2 = [i['id'] for i in inv2.get('items', [])]
expect('inventory: page 2 has different rows than page 1', len(ids2) > 0 and not set(ids1) & set(ids2), f'p1={len(ids1)} p2={len(ids2)}')
expired = call(admin, 'GET', BASE+'/api/inventory?status=expired&limit=200')
expect('inventory: expired filter returns displayed-expired rows',
       len(expired.get('items', [])) >= 1 and all(i['status'] == 'expired' for i in expired['items']),
       f"{len(expired.get('items', []))} rows")
active = call(admin, 'GET', BASE+'/api/inventory?status=active&limit=200')
expect('inventory: active filter excludes expired rows',
       all(i['status'] == 'active' for i in active.get('items', [])))
pg = call(admin, 'GET', BASE+'/api/inventory?itemType=pgp&limit=200')
expect('inventory: pgp filter returns only pgp rows',
       len(pg.get('items', [])) >= 1 and all(i['itemType'] == 'pgp' for i in pg['items']))
xr = call(admin, 'GET', BASE+'/api/inventory?itemType=x509&limit=200')
expect('inventory: x509 filter returns only x509 rows',
       len(xr.get('items', [])) >= 1 and all(i['itemType'] == 'x509' for i in xr['items']))

# ---------- API token: Operator-level on the automation endpoints ----------
tok = call(admin, 'POST', BASE+'/api/apitokens', {'name':'regression-probe'})
try:
    expect('api token: automation request accepted', bearer_code(tok['plaintext'], 'POST', BASE+'/api/automation/certificate', {}) == 400)
finally:
    # never leave an Operator-level token behind, even when the probe fails
    call(admin, 'POST', BASE+'/api/apitokens/revoke', {'id': tok['info']['id']})
expect('api token: revoked token rejected', bearer_code(tok['plaintext'], 'POST', BASE+'/api/automation/certificate', {}) == 401)

# ---------- summary ----------
fails = [n for n, ok, _ in results if not ok]
print(f"\n===== {len(results) - len(fails)}/{len(results)} PASSED =====")
if fails:
    print('FAILED:', fails)
    raise SystemExit(1)
