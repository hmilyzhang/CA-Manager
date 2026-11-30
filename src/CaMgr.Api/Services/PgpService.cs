using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using BigInteger = Org.BouncyCastle.Math.BigInteger;
using Org.BouncyCastle.Security;

namespace CaMgr.Api.Services;

public sealed record PgpKeyRequest(
    string Name,          // display name
    string Email,         // optional
    string Algorithm,     // RSA3072 | RSA4096 | ECC (Ed25519 + X25519)
    string Password,      // protects the private key; may be empty (strongly discouraged)
    int ValidityYears,    // 0 = no expiry
    string? Usage = null);// sign_encrypt (default) | sign | encrypt | auth

public sealed record PgpKeyResult(
    string KeyId,
    string Fingerprint,
    string UserId,
    string Algorithm,
    DateTime CreatedAt,
    DateTime? ExpiresAt,
    string PublicKeyAsc,
    string PrivateKeyAsc,
    string FileNameBase,
    string Usage);

/// <summary>
/// Generates OpenPGP key pairs for file encryption (GnuPG-compatible, ASCII-armored).
/// Key material exists only in memory during the request; the server stores nothing
/// but an audit row. The private key is protected with the caller-supplied passphrase.
/// </summary>
public sealed class PgpService(ILogger<PgpService> log)
{
    public (PgpKeyResult? result, string error) Validate(PgpKeyRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 100)
            return (null, "请填写姓名 (Name)");
        if (req.Name.Contains('(') || req.Name.Contains(')') || req.Name.Contains('<') || req.Name.Contains('>'))
            return (null, "姓名不能包含 ( ) < > 字符");
        if (!string.IsNullOrWhiteSpace(req.Email))
        {
            if (!req.Email.Contains('@') || req.Email.Contains(' ') || req.Email.Length > 100)
                return (null, "邮箱格式无效");
        }
        if (req.Algorithm is not ("RSA3072" or "RSA4096" or "ECC"))
            return (null, "算法无效");
        if (NormalizeUsage(req.Usage) is null)
            return (null, "用途无效（可选：sign_encrypt / sign / encrypt / auth）");
        if (string.IsNullOrEmpty(req.Password))
            return (null, "请设置私钥密码（文件加密私钥必须加密保护）");
        if (req.Password.Length < 8)
            return (null, "私钥密码至少 8 位");
        if (req.ValidityYears is < 0 or > 10)
            return (null, "有效期需在 0-10 年（0=永不过期）");
        return (null, "");
    }

    /// <summary>Key usage profiles: null/empty means the general sign+encrypt pair.</summary>
    public static string? NormalizeUsage(string? usage) => string.IsNullOrWhiteSpace(usage)
        ? "sign_encrypt"
        : usage.Trim() switch
        {
            "sign_encrypt" => "sign_encrypt",
            "sign" => "sign",
            "encrypt" => "encrypt",
            "auth" => "auth",
            _ => null,
        };

    public PgpKeyResult Generate(PgpKeyRequest req)
    {
        var usage = NormalizeUsage(req.Usage)!;
        var userId = string.IsNullOrWhiteSpace(req.Email) ? req.Name : $"{req.Name} <{req.Email}>";
        var created = DateTime.UtcNow;
        var expires = req.ValidityYears > 0 ? created.AddYears(req.ValidityYears) : (DateTime?)null;
        long expirySeconds = req.ValidityYears > 0 ? (long)TimeSpan.FromDays(365 * req.ValidityYears).TotalSeconds : 0;

        var random = new SecureRandom();

        // master key capabilities: sign-capable for signing profiles, certify-only otherwise
        var masterFlags = usage is "sign_encrypt" or "sign"
            ? PgpKeyFlags.CanSign | PgpKeyFlags.CanCertify
            : PgpKeyFlags.CanCertify;

        IAsymmetricCipherKeyPairGenerator masterGen;
        PublicKeyAlgorithmTag masterAlg;
        if (req.Algorithm == "ECC")
        {
            masterAlg = PublicKeyAlgorithmTag.EdDsa;
            var m = new Ed25519KeyPairGenerator();
            m.Init(new Ed25519KeyGenerationParameters(random));
            masterGen = m;
        }
        else
        {
            masterAlg = PublicKeyAlgorithmTag.RsaGeneral;
            var m = new RsaKeyPairGenerator();
            m.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), random, req.Algorithm == "RSA4096" ? 4096 : 3072, 25));
            masterGen = m;
        }

        // subkey per usage: encryption for encrypt-capable profiles, an authentication
        // (signing-capable, e.g. SSH) key for auth; a sign-only key has no subkey
        var needEncryptSub = usage is "sign_encrypt" or "encrypt";
        var needAuthSub = usage == "auth";
        PgpKeyPair? subPair = null;
        var subSub = new PgpSignatureSubpacketGenerator();
        if (needEncryptSub || needAuthSub)
        {
            IAsymmetricCipherKeyPairGenerator subGen;
            PublicKeyAlgorithmTag subAlg;
            if (needAuthSub)
            {
                // ECDH keys cannot authenticate - auth subkeys are Ed25519 (ECC) or RSA
                if (req.Algorithm == "ECC")
                {
                    subAlg = PublicKeyAlgorithmTag.EdDsa;
                    var s = new Ed25519KeyPairGenerator();
                    s.Init(new Ed25519KeyGenerationParameters(random));
                    subGen = s;
                }
                else
                {
                    subAlg = PublicKeyAlgorithmTag.RsaGeneral;
                    var s = new RsaKeyPairGenerator();
                    s.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), random, req.Algorithm == "RSA4096" ? 4096 : 3072, 25));
                    subGen = s;
                }
                // RFC 4880 key flag 0x20 = this key may be used for authentication
                // (BouncyCastle's PgpKeyFlags class only defines the certify/sign/encrypt constants)
                subSub.SetKeyFlags(false, 0x20);
            }
            else
            {
                if (req.Algorithm == "ECC")
                {
                    subAlg = PublicKeyAlgorithmTag.ECDH;
                    var s = new X25519KeyPairGenerator();
                    s.Init(new X25519KeyGenerationParameters(random));
                    subGen = s;
                }
                else
                {
                    subAlg = PublicKeyAlgorithmTag.RsaGeneral;
                    var s = new RsaKeyPairGenerator();
                    s.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), random, req.Algorithm == "RSA4096" ? 4096 : 3072, 25));
                    subGen = s;
                }
                subSub.SetKeyFlags(false, PgpKeyFlags.CanEncryptCommunications | PgpKeyFlags.CanEncryptStorage);
            }
            if (expirySeconds > 0) subSub.SetKeyExpirationTime(false, expirySeconds);
            subPair = new PgpKeyPair(subAlg, subGen.GenerateKeyPair(), created);
        }

        var masterPair = new PgpKeyPair(masterAlg, masterGen.GenerateKeyPair(), created);

        var masterSub = new PgpSignatureSubpacketGenerator();
        masterSub.SetKeyFlags(false, masterFlags);
        masterSub.SetPreferredSymmetricAlgorithms(false, [(int)SymmetricKeyAlgorithmTag.Aes256, (int)SymmetricKeyAlgorithmTag.Aes192]);
        masterSub.SetPreferredHashAlgorithms(false, [(int)HashAlgorithmTag.Sha512, (int)HashAlgorithmTag.Sha384, (int)HashAlgorithmTag.Sha256]);
        if (expirySeconds > 0) masterSub.SetKeyExpirationTime(false, expirySeconds);

        var ring = new PgpKeyRingGenerator(
            PgpSignature.PositiveCertification,
            masterPair,
            userId,
            SymmetricKeyAlgorithmTag.Aes256,
            req.Password.ToCharArray(),
            true,
            masterSub.Generate(),
            null,
            random);
        if (subPair is not null) ring.AddSubKey(subPair, subSub.Generate(), null, HashAlgorithmTag.Sha512);

        var secretRing = ring.GenerateSecretKeyRing();
        var publicRing = ring.GeneratePublicKeyRing();

        var pubAsc = Armor(publicRing.GetEncoded(), "PGP PUBLIC KEY BLOCK");
        var privAsc = Armor(secretRing.GetEncoded(), "PGP PRIVATE KEY BLOCK");

        var fingerprint = Convert.ToHexString(FingerprintOf(publicRing)).ToLowerInvariant();
        var keyId = fingerprint[^16..];
        // display text: ECC auth/sign-only keys have no X25519 part; non-default usages are appended
        var algoText = req.Algorithm == "ECC" && needEncryptSub ? "Ed25519 + X25519" : req.Algorithm == "ECC" ? "Ed25519" : req.Algorithm;
        algoText = usage switch
        {
            "sign" => algoText + " · sign-only",
            "encrypt" => algoText + " · encrypt-only",
            "auth" => algoText + " · auth",
            _ => algoText,
        };

        log.LogInformation("PGP key generated: id={KeyId} user={UserId} algo={Algo} usage={Usage}", keyId, userId, algoText, usage);
        return new PgpKeyResult(keyId, FormatFp(fingerprint), userId, algoText,
            created.ToLocalTime(), expires?.ToLocalTime(), pubAsc, privAsc, Sanitize(userId), usage);
    }

    private static byte[] masterKeyFingerprint(PgpPublicKeyRingBundle bundle)
    {
        foreach (PgpPublicKeyRing ring in bundle.GetKeyRings())
            return ring.GetPublicKey().GetFingerprint();
        throw new InvalidOperationException("empty keyring");
    }

    public static byte[] FingerprintOf(PgpPublicKeyRing ring) => ring.GetPublicKey().GetFingerprint();

    private static string FormatFp(string hex) =>
        string.Join(" ", Enumerable.Range(0, hex.Length / 4).Select(i => hex.Substring(i * 4, 4).ToUpperInvariant()));

    private static string Sanitize(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in s.ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-');
        return sb.ToString().Trim('-');
    }

    private static string Armor(byte[] der, string label)
    {
        var s = Convert.ToBase64String(der);
        var sb = new System.Text.StringBuilder();
        sb.Append("-----BEGIN ").Append(label).Append("-----\n\n");
        for (int i = 0; i < s.Length; i += 64)
            sb.Append(s.Substring(i, Math.Min(64, s.Length - i))).Append('\n');
        sb.Append('=').Append(Crc24Base64(der)).Append('\n');
        sb.Append("-----END ").Append(label).Append("-----");
        return sb.ToString();
    }

    /// <summary>RFC 4880 §6.1 CRC-24 armor checksum, base64 encoded to 4 chars.</summary>
    private static string Crc24Base64(byte[] data)
    {
        uint crc = 0xB704CE;
        foreach (var b in data)
        {
            crc ^= (uint)b << 16;
            for (int i = 0; i < 8; i++)
            {
                crc <<= 1;
                if ((crc & 0x1000000) != 0) crc ^= 0x1864CFB;
            }
        }
        return Convert.ToBase64String([(byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }
}
