# PQC Readiness / 后量子密码就绪指南

> English | [简体中文](pqc-readiness.zh-CN.md)

CA-Manager's post-quantum cryptography (PQC) support status, layer by layer, with
everything needed to enable ML-DSA certificates.

## Current status by layer / 各层现状

| Layer | Algorithms | Quantum-safe? | Status |
|-------|-----------|---------------|--------|
| Symmetric (escrow, cookies, kits) | AES-256-GCM, SHA-384/512 | ✅ already | No change needed |
| Password hashing / token hashing | PBKDF2-SHA256, SHA-256 | ✅ acceptable | No change needed |
| **TLS transport** | OS-provided (schannel / OpenSSL) | ⚠️ enable hybrid | Server 2025: install KB5099536 (2026-07), enable hybrid ML-KEM groups via GPO. OpenSSL 3.5+ has X25519MLKEM768 on by default |
| **X.509 certificates** | RSA / ECDSA (classical) | ❌ classical | ML-DSA supported via this release (see below) — issuance requires an ML-DSA CA hierarchy |
| **OpenPGP keys** | Ed25519/X25519, RSA | ❌ classical | Blocked: BouncyCastle C# does not implement RFC 9980 (OpenPGP PQC) yet — issue [#714](https://github.com/bcgit/bc-csharp/issues/714) |

## ML-DSA certificates (FIPS 204) — what CA-Manager does

From this version, self-service submissions and the automation API accept the
post-quantum signature algorithms **ML-DSA-44 / ML-DSA-65 / ML-DSA-87**:

- The server generates an ML-DSA key pair with .NET 10 (`MLDsa.GenerateKey`), builds a
  PKCS#10 CSR (`CertificateRequest(subject, MLDsa)`, pure ML-DSA signature, no external
  hash) with SAN + EKU extensions
- The key is escrowed (DPAPI-encrypted, retained) and the ZIP kit includes `.key` + `.pfx`
- The certreq INF in the kit matches the AD CS ML-DSA template requirements exactly:
  `ProviderName = "ML-DSA:65#Microsoft Software Key Storage Provider"`, `KeyAlgorithm`,
  `HashAlgorithm = NoHash`, `KeySpec = AT_SIGNATURE`, `KeyUsage = 0x80` (signature only —
  ML-DSA templates must exclude key encipherment/agreement)
- Renewal re-keys ML-DSA certificates as ML-DSA (no silent downgrade to RSA)

Display: PQC public keys show their parameter set (ML-DSA-44/65/87); signature algorithms
resolve their OIDs. CSR key-size shows "—" for PQC keys (graceful).

## What you must provide (infrastructure)

Microsoft requirements for ML-DSA in AD CS (Phase 1, as of 2026):

1. **A NEW ML-DSA CA hierarchy** — ML-DSA CAs cannot be migrated in place; build a parallel
   hierarchy: `Install-AdcsCertificationAuthority -KeyLength 20736 -HashAlgorithm NoHash
   -CryptoProviderName "ML-DSA:87#Microsoft Software Key Storage Provider"`
2. **CA on Windows Server 2025 with KB5087539 (2026-05) or later**
3. **Templates**: duplicate a template in certtmpl.msc → Compatibility = Windows Server
   2008+ (so CNG providers appear) → Request Handling Purpose = **Signature** →
   Cryptography = **Key Storage Provider**, algorithm **ML-DSA:44/65/87** → Key Usage must
   exclude Key Encipherment; EKU must exclude EFS/Secure Email
4. **Clients**: Windows 11 26H2, or 24H2/25H2 with KB5067036+ (older Windows cannot use
   ML-DSA certificates)
5. Grant the CA-Manager service computer account **Read+Enroll** on the ML-DSA template

Until that hierarchy exists, ML-DSA submissions are accepted by CA-Manager but the CA will
deny them — which is expected.

## Roadmap / 阶段

| Phase | Item | Status |
|-------|------|--------|
| 1 | ML-DSA submission pipeline (this release) | ✅ done |
| 1 | PQC readiness panel + template scan | ✅ done |
| 2 | ML-DSA issuance E2E verification | ⏳ needs the ML-DSA CA hierarchy |
| 2 | ML-KEM enrollment | ⏳ Microsoft Phase 2 (not available) |
| — | OpenPGP PQC (RFC 9980) | ⛔ blocked on BouncyCastle [#714](https://github.com/bcgit/bc-csharp/issues/714) |

## Decision record: OpenPGP PQC (2026-12) — deferred until upstream support

**Decision**: keep BouncyCastle.Cryptography 2.7.0 and defer OpenPGP PQC until upstream
implements RFC 9980. Three paths were evaluated:

| Path | Risk assessment |
|------|----------------|
| Upgrade BouncyCastle to 2.8.0-beta | Pure risk, zero benefit — no OpenPGP PQC in the beta; BC is the **only crypto library** used by four subsystems (PGP generation, CSR/CMS/CRL parsing, escrow/kits), so a beta bump touches all of them |
| Hand-roll RFC 9980 v6 packets on the existing ML primitives | Implementing a crypto protocol, not writing code: byte-exact interoperability with GnuPG 2.5/Sequoia (v6 framing, fingerprint computation, ML-DSA encoding, ML-KEM+X25519 composite encapsulation, AES-256 key wrap, SHA3-256 combiner), security review, an evolving spec, and a cross-implementation test matrix — weeks of expert work, and upstream will do it again |
| Sequoia CLI sidecar (the only complete RFC 9980 implementation) | Dual crypto stacks (classical keys in BC, PQC keys in Sequoia) with divergent keyring/passphrase/escrow semantics plus a new external Windows dependency; medium risk, limited benefit |

**Trigger for re-evaluation**: BouncyCastle.Cryptography ships a release containing
OpenPGP PQC (RFC 9980) support — watch [issue #714](https://github.com/bcgit/bc-csharp/issues/714).
Integration is a single point: the generation logic is already consolidated in
`PgpService` (`Algorithm` option + generator branches).

**Interim mitigation**: the classical-vs-PQC exposure is bounded by the existing
**1-year key rotation** design (PQC subkeys can be added without re-issuing identities
once the library supports it, per RFC 9980's v4-subkey allowance for ML-KEM-768+X25519);
peer-side adopters (Sequoia, GnuPG 2.5) can use PQC keys with today's classical
recipients unaffected.

## References

- [Post-Quantum Cryptography in .NET 10](https://devblogs.microsoft.com/dotnet/post-quantum-cryptography-in-dotnet)
- [AD CS PQC overview](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/post-quantum-cryptography-overview)
- [ML-DSA in AD CS](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/ml-dsa-overview)
- [Configure ML-DSA templates](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/configure-ml-dsa-certificate-templates)
- [Configure an ML-DSA CA](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/configure-ml-dsa-certification-authority)
- [RFC 9980 (OpenPGP PQC)](https://datatracker.ietf.org/doc/rfc9980/)
- [BouncyCastle issue #714](https://github.com/bcgit/bc-csharp/issues/714)
