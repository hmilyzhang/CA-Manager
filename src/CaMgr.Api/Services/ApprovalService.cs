using System.Security.Cryptography;
using CaMgr.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace CaMgr.Api.Services;

public sealed record ApprovalDto
{
    public int Id { get; set; }
    public string Username { get; set; } = "";
    public string Type { get; set; } = "";
    public string Template { get; set; } = "";
    public string CommonName { get; set; } = "";
    public string San { get; set; } = "";
    public string KeyAlgorithm { get; set; } = "";
    public string Status { get; set; } = "";
    public int? RequestId { get; set; }
    public int? Disposition { get; set; }
    public string Comment { get; set; } = "";
    public string DecidedBy { get; set; } = "";
    public DateTime? DecidedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool Downloadable { get; set; }   // approved + issued + key escrow still held
    public bool Own { get; set; }            // submitted by the calling user
}

/// <summary>
/// Approval workflow for viewer submissions: the CSR/key material is held in the app
/// until an operator/admin approves; only then is the request submitted to the CA.
/// Self-service private keys are escrowed encrypted (AES-GCM with the submitter's PFX
/// password) and wiped on first download or rejection.
/// </summary>
public sealed class ApprovalService(
    IDbContextFactory<AppDbContext> dbf,
    SelfServiceCertService selfService,
    PgpService pgp,
    CaRequestService submitter,
    CaDbService db,
    InventoryService inventory,
    MailService mail,
    SettingsService settings,
    ILogger<ApprovalService> log)
{
    public async Task<int> CreateCsrAsync(string username, string template, string csr)
    {
        await using var db = dbf.CreateDbContext();
        var entry = new ApprovalRequestEntity
        {
            Username = username,
            Type = "csr",
            Template = template ?? "",
            CommonName = "(from CSR)",
            CsrBase64 = NormalizeCsr(csr),
            Status = "pending",
            CreatedAt = DateTime.UtcNow,
        };
        db.ApprovalRequests.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }

    public async Task<int> CreateSelfServiceAsync(string username, SelfServiceRequest req)
    {
        var (csrDer, pkcs8) = selfService.BuildCsr(req);
        var blob = SelfServiceCertService.EncryptKeyBlob(pkcs8, req.PfxPassword!);
        await using var db = dbf.CreateDbContext();
        var entry = new ApprovalRequestEntity
        {
            Username = username,
            Type = "self",
            Template = req.Template,
            CommonName = req.CommonName,
            SanCsv = string.Join(",", (req.San ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())),
            KeyAlgorithm = req.KeyAlgorithm,
            CsrBase64 = Convert.ToBase64String(csrDer),
            KeyBlob = blob,
            Status = "pending",
            CreatedAt = DateTime.UtcNow,
        };
        db.ApprovalRequests.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }

    /// <summary>CA request ids owned by a viewer (via their approved submissions).</summary>
    public async Task<HashSet<int>> GetOwnedRequestIdsAsync(string username)
    {
        await using var ctx = dbf.CreateDbContext();
        var ids = await ctx.ApprovalRequests.AsNoTracking()
            .Where(a => a.Username == username && a.RequestId != null)
            .Select(a => a.RequestId!.Value).ToListAsync();
        return [.. ids];
    }

    /// <summary>PGP key request from a viewer: the key pair is generated immediately and the
    /// passphrase-protected secret key ring is escrowed until approval (one-time download).</summary>
    public async Task<(int id, string keyId)> CreatePgpAsync(string username, PgpKeyRequest req)
    {
        var result = pgp.Generate(req);
        await using var db = dbf.CreateDbContext();
        var entry = new ApprovalRequestEntity
        {
            Username = username,
            Type = "pgp",
            Template = "",
            CommonName = result.UserId,
            KeyAlgorithm = result.Algorithm,
            CsrBase64 = result.PublicKeyAsc,                                        // public key (safe to keep)
            KeyBlob = System.Text.Encoding.UTF8.GetBytes(result.PrivateKeyAsc),     // secret ring, passphrase-protected by PGP itself
            Status = "pending",
            // keyId / fingerprint / expiry / validity are parsed on approval to create the tracking record;
            // the fingerprint is stored without spaces so the parser can capture it in one token
            Comment = $"keyId={result.KeyId} fp={result.Fingerprint.Replace(" ", "")} expires={(result.ExpiresAt?.ToString("yyyy-MM-dd") ?? "never")} validity={req.ValidityYears}",
            CreatedAt = DateTime.UtcNow,
        };
        db.ApprovalRequests.Add(entry);
        await db.SaveChangesAsync();
        return (entry.Id, result.KeyId);
    }

    public async Task<List<ApprovalDto>> ListAsync(string? status, string caller, bool canSeeAll)
    {
        await using var db = dbf.CreateDbContext();
        var q = db.ApprovalRequests.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status) && status != "all")
            q = q.Where(a => a.Status == status);
        if (!canSeeAll)
            q = q.Where(a => a.Username == caller);
        var rows = await q.OrderByDescending(a => a.Id).Take(500).ToListAsync();
        return rows.Select(a => new ApprovalDto
        {
            Id = a.Id,
            Username = a.Username,
            Type = a.Type,
            Template = a.Template,
            CommonName = a.CommonName,
            San = a.SanCsv,
            KeyAlgorithm = a.KeyAlgorithm,
            Status = a.Status,
            RequestId = a.RequestId,
            Disposition = a.Disposition,
            Comment = a.Comment,
            DecidedBy = a.DecidedBy,
            DecidedAt = a.DecidedAt,
            CreatedAt = a.CreatedAt,
            Downloadable = a.Status == "approved" && a.KeyBlob != null &&
                           (a.Type == "self" ? a.RequestId != null : a.Type == "pgp"),
            Own = a.Username == caller,
        }).ToList();
    }

    /// <summary>Approves and submits to the CA. Returns (requestId, disposition).</summary>
    public async Task<(int requestId, int disposition)> ApproveAsync(int id, string decidedBy)
    {
        await using var db = dbf.CreateDbContext();
        var row = await db.ApprovalRequests.FirstOrDefaultAsync(a => a.Id == id)
            ?? throw new InvalidOperationException("审批记录不存在");
        if (row.Status != "pending")
            throw new InvalidOperationException("该申请已被处理");

        if (row.Type == "pgp")
        {
            // nothing to submit to the CA - the escrowed key just becomes downloadable
            row.Status = "approved";
            row.DecidedBy = decidedBy;
            row.DecidedAt = DateTime.UtcNow;
            // the key is deliverable from this moment on - register the tracking record
            // (keyId / fingerprint / expiry / validity were stored in the comment at submission)
            var meta = System.Text.RegularExpressions.Regex.Match(row.Comment,
                "keyId=(?<key>[^ ]+) fp=(?<fp>[0-9A-Fa-f]+) expires=(?<exp>[^ ]+) validity=(?<years>\\d+)");
            if (meta.Success)
            {
                try
                {
                    var years = int.Parse(meta.Groups["years"].Value);
                    var expiresAt = meta.Groups["exp"].Value == "never"
                        ? DateTime.UtcNow.AddYears(100)
                        : DateTime.Parse(meta.Groups["exp"].Value, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime();
                    await inventory.AddPgpRecordAsync(row.Username, row.CommonName, meta.Groups["key"].Value,
                        meta.Groups["fp"].Value, row.KeyAlgorithm, years, expiresAt);
                }
                catch (Exception ex)
                {
                    // the approval itself must not fail over the tracking record
                    log.LogWarning(ex, "failed to create the PGP tracking record for approval {Id}", row.Id);
                }
            }
            await db.SaveChangesAsync();
            return (0, 0);
        }

        var sanAttribute = row.Type == "self"
            ? SelfServiceCertService.BuildSanAttribute(row.CommonName, row.SanCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : null;
        var result = await submitter.SubmitAsync(row.CsrBase64, row.Template, sanAttribute);

        row.Status = "approved";
        row.RequestId = result.RequestId;
        row.Disposition = result.Disposition;
        row.DecidedBy = decidedBy;
        row.DecidedAt = DateTime.UtcNow;
        // escrowed key no longer needed when the CA denied the request outright
        if (result.Disposition is 2 or 1) row.KeyBlob = null;
        await db.SaveChangesAsync();

        if (result.Disposition is 3 or 4)
        {
            var subj = row.Type == "self" ? row.CommonName : "";
            try
            {
                await inventory.UpsertX509Async(result.RequestId,
                    (await dbf.CreateDbContextAsync()).Users.Where(u => u.Username == row.Username).Select(u => u.Username).FirstOrDefault() ?? row.Username,
                    subj, DateTime.UtcNow, DateTime.UtcNow.AddYears(1), row.Username);
            }
            catch { /* inventory must never block approval */ }
        }
        await db.SaveChangesAsync();
        return (result.RequestId, result.Disposition);
    }

    public async Task RejectAsync(int id, string decidedBy, string comment)
    {
        await using var db = dbf.CreateDbContext();
        var row = await db.ApprovalRequests.FirstOrDefaultAsync(a => a.Id == id)
            ?? throw new InvalidOperationException("审批记录不存在");
        if (row.Status != "pending")
            throw new InvalidOperationException("该申请已被处理");
        row.Status = "rejected";
        row.Comment = comment ?? "";
        row.DecidedBy = decidedBy;
        row.DecidedAt = DateTime.UtcNow;
        row.KeyBlob = null; // wipe escrowed key material
        await db.SaveChangesAsync();
    }

    private sealed record DownloadMaterial(ApprovalRequestEntity Row, byte[] CertDer, byte[]? Pkcs8);

    /// <summary>Shared loader for the one-time downloads: guards, issued certificate and escrow
    /// decryption. When requireEscrow is false, a row without escrowed key material (paste-CSR
    /// requests) is allowed through with Pkcs8 = null instead of failing.</summary>
    private async Task<DownloadMaterial> LoadForDownloadAsync(int id, string caller, bool isOperator, string password, bool requireEscrow)
    {
        await using var ctx = dbf.CreateDbContext();
        var row = await ctx.ApprovalRequests.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id)
            ?? throw new InvalidOperationException("审批记录不存在");
        if (!isOperator && row.Username != caller)
            throw new InvalidOperationException("只能下载本人申请的文件");
        if (row.Status != "approved" || row.RequestId is null)
            throw new InvalidOperationException("该申请尚未批准");
        if (row.KeyBlob is null)
        {
            if (!requireEscrow) return new DownloadMaterial(row, [], null);
            throw new InvalidOperationException("私钥已提取或不存在（只能下载一次）");
        }
        if (string.IsNullOrEmpty(password))
            throw new InvalidOperationException("请输入下载密码");

        // fetch the issued certificate from the CA database
        var certRow = await db.GetRowAsync(row.RequestId.Value, [DbCol.RawCertificate]);
        var der = CaDbService.Bytes(certRow, DbCol.RawCertificate);
        if (der is null || der.Length == 0)
            throw new InvalidOperationException("证书尚未由 CA 颁发（可能仍在审批/待处理状态），请稍后再试");

        byte[] pkcs8;
        try { pkcs8 = SelfServiceCertService.DecryptKeyBlob(row.KeyBlob, password); }
        catch (CryptographicException) { throw new InvalidOperationException("PFX 密码不正确"); }
        return new DownloadMaterial(row, der, pkcs8);
    }

    /// <summary>Wipes the escrowed key after a one-time download has been built successfully.</summary>
    private async Task WipeEscrowAsync(int id)
    {
        await using var ctx = dbf.CreateDbContext();
        var row = await ctx.ApprovalRequests.FirstOrDefaultAsync(a => a.Id == id);
        if (row is not null && row.KeyBlob is not null)
        {
            row.KeyBlob = null;
            await ctx.SaveChangesAsync();
        }
    }

    /// <summary>Builds the PFX for an approved self-service request and wipes the escrowed key.</summary>
    public async Task<(byte[] pfx, string fileName)> BuildPfxAsync(int id, string caller, bool isOperator, string password)
    {
        var (row, der, pkcs8) = await LoadForDownloadAsync(id, caller, isOperator, password, requireEscrow: true);
        var pfx = SelfServiceCertService.BuildPfxFromPkcs8(pkcs8!, row.KeyAlgorithm, der, password);
        await WipeEscrowAsync(id);
        return (pfx, $"{row.CommonName}.pfx");
    }

    /// <summary>Builds the one-time ZIP deployment kit for an approved request and wipes the escrow:
    /// certificate (cer/pem), private key (key), PFX, the original CSR (req), a synthesized
    /// certreq INF with the request parameters, and a README. Paste-CSR requests ship without
    /// key/pfx - the private key never left the requester's machine.</summary>
    public async Task<(byte[] zip, string fileName)> BuildKitAsync(int id, string caller, bool isOperator, string password)
    {
        var (row, der, pkcs8) = await LoadForDownloadAsync(id, caller, isOperator, password, requireEscrow: false);
        // a self-service row whose escrow is already wiped must fail like the PFX endpoint -
        // silently handing out a slimmed kit (no key/pfx) would look like a complete deployment package
        if (row.Type == "self" && pkcs8 is null)
            throw new InvalidOperationException("私钥已提取或不存在（只能下载一次）");
        var baseName = System.Text.RegularExpressions.Regex.Replace(row.CommonName ?? $"approval-{id}", "[^A-Za-z0-9._-]", "-");
        var hasKey = pkcs8 is not null;
        var csrDer = TryDecodeCsr(row.CsrBase64);
        var (sanAttr, subjectDn) = BuildInfSubjectFields(row, csrDer);

        using var zipMs = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(zipMs, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            void AddText(string name, string content)
            {
                var e = archive.CreateEntry(name);
                using var s = e.Open();
                using var w = new StreamWriter(s, new System.Text.UTF8Encoding(false));
                w.Write(content);
            }
            void AddBytes(string name, byte[] bytes)
            {
                var e = archive.CreateEntry(name);
                using var s = e.Open();
                s.Write(bytes, 0, bytes.Length);
            }

            AddBytes($"{baseName}.cer", der);
            AddText($"{baseName}.pem", SelfServiceCertService.CertToPem(der));
            if (hasKey)
            {
                AddText($"{baseName}.key", SelfServiceCertService.Pkcs8ToPem(pkcs8!));
                AddBytes($"{baseName}.pfx", SelfServiceCertService.BuildPfxFromPkcs8(pkcs8!, row.KeyAlgorithm, der, password));
            }
            if (csrDer is { Length: > 0 })
                AddText($"{baseName}.req", SelfServiceCertService.CsrToPem(csrDer));
            AddText($"{baseName}.inf", SelfServiceCertService.BuildRequestInf(row.CommonName, sanAttr, row.KeyAlgorithm, row.Template, subjectDn));

            var readme = new System.Text.StringBuilder();
            readme.AppendLine($"CA-Manager certificate deployment kit - request #{row.RequestId} - {row.CommonName}");
            readme.AppendLine();
            readme.AppendLine($"{baseName}.cer  - certificate (DER)");
            readme.AppendLine($"{baseName}.pem  - certificate (PEM)");
            if (hasKey)
            {
                readme.AppendLine($"{baseName}.key  - private key (PKCS#8 PEM, protected by nothing but your file system - keep it safe)");
                readme.AppendLine($"{baseName}.pfx  - certificate + private key (PKCS#12, password = the PFX password chosen at submission)");
            }
            else
            {
                readme.AppendLine($"(paste-CSR request: no .key/.pfx in this kit - the private key never left the requester's machine)");
            }
            if (csrDer is { Length: > 0 }) readme.AppendLine($"{baseName}.req  - original PKCS#10 certificate request (CSR)");
            readme.AppendLine($"{baseName}.inf  - request parameters in certreq INF format (reference / renewal)");
            readme.AppendLine();
            readme.AppendLine("The server has destroyed its copy of the private key after this download - keep .key/.pfx safe.");
            readme.AppendLine("服务器在本次下载后已销毁暂存私钥，请妥善保管 .key/.pfx 文件。");
            readme.AppendLine();
            readme.AppendLine("Windows (IIS): import the .pfx (Personal Information Exchange) into the machine store.");
            readme.AppendLine("nginx / haproxy: cert = .pem, key = .key (both PEM encoded).");
            AddText("README.txt", readme.ToString());
        }
        await WipeEscrowAsync(id);
        return (zipMs.ToArray(), $"{baseName}-kit.zip");
    }

    private static byte[]? TryDecodeCsr(string? csrBase64)
    {
        if (string.IsNullOrWhiteSpace(csrBase64)) return null;
        try
        {
            var der = Convert.FromBase64String(csrBase64.Trim());
            return der.Length > 0 ? der : null;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>INF subject fields: self-service rows know CN + SAN list; paste-CSR rows fall back
    /// to parsing the stored CSR (subject DN), leaving the SAN line empty rather than guessing.</summary>
    private (string sanAttr, string? subjectDn) BuildInfSubjectFields(ApprovalRequestEntity row, byte[]? csrDer)
    {
        if (row.Type == "self")
        {
            var sans = (row.SanCsv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return (SelfServiceCertService.BuildSanAttribute(row.CommonName, sans), null);
        }
        if (csrDer is { Length: > 0 })
        {
            var info = CryptoParse.ParseCsr(csrDer);
            if (info is not null)
                return ("", info.Subject);
        }
        return ("", null);
    }

    /// <summary>One-time download of the approved PGP key pair; wipes the escrowed private key.</summary>
    public async Task<(string publicKeyAsc, string privateKeyAsc, string fileNameBase)> DownloadPgpAsync(int id, string caller, bool isOperator)
    {
        await using var ctx = dbf.CreateDbContext();
        var row = await ctx.ApprovalRequests.FirstOrDefaultAsync(a => a.Id == id)
            ?? throw new InvalidOperationException("审批记录不存在");
        if (!isOperator && row.Username != caller)
            throw new InvalidOperationException("只能下载本人申请的密钥");
        if (row.Status != "approved" || row.Type != "pgp")
            throw new InvalidOperationException("该申请尚未批准");
        if (row.KeyBlob is null)
            throw new InvalidOperationException("私钥已提取或不存在（只能下载一次）");

        var privateKeyAsc = System.Text.Encoding.UTF8.GetString(row.KeyBlob);
        var publicKeyAsc = row.CsrBase64;
        row.KeyBlob = null; // one-time download
        await ctx.SaveChangesAsync();
        var safeName = row.CommonName.Replace(" ", "-");
        foreach (var c in new[] { "<", ">", "@", "\"", "'" }) safeName = safeName.Replace(c, "-");
        return (publicKeyAsc, privateKeyAsc, safeName);
    }

    /// <summary>Fire-and-forget approval-request mail to the fixed recipients (best effort).</summary>
    public void NotifySubmission(string username, string type, string cn, string template)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var smtp = await mail.GetConfigAsync();
                if (!smtp.Enabled) return;
                var opt = await GetRecipientsAsync();
                if (opt.Count == 0) return;
                var typeText = type == "self" ? "Self-service generation" : "CSR submission";
                var html = "<div style=\"font-family:Segoe UI,Microsoft YaHei,Arial,sans-serif\">" +
                           $"<h3 style=\"color:#2563eb\">证书申请待审批</h3>" +
                           $"<p>用户 <b>{System.Net.WebUtility.HtmlEncode(username)}</b> 提交了证书申请，请登录 CA-Manager 在“审批”页面处理：</p>" +
                           "<table style=\"border-collapse:collapse;font-size:13px\" cellpadding=\"6\" border=\"1\">" +
                           $"<tr><td>类型</td><td>{typeText}</td></tr>" +
                           $"<tr><td>通用名称</td><td>{System.Net.WebUtility.HtmlEncode(cn)}</td></tr>" +
                           $"<tr><td>模板</td><td>{System.Net.WebUtility.HtmlEncode(template)}</td></tr>" +
                           "</table></div>";
                await mail.SendAsync(smtp, opt, "[CA-Manager] 证书申请待审批", html);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "approval notification mail failed");
            }
        });
    }

    private async Task<List<string>> GetRecipientsAsync()
    {
        var v = await settings.GetAsync("notify.recipients", "");
        return v.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private static string NormalizeCsr(string input)
    {
        var s = input.Trim();
        if (s.Contains("-----BEGIN"))
        {
            var body = System.Text.RegularExpressions.Regex.Replace(s, @"-----[A-Z 0-9]*-----", "");
            return body.Replace("\r", "").Replace("\n", "").Trim();
        }
        return s;
    }
}
