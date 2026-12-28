using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CaMgr.Api.CaInterop;
using CaMgr.Api.Data;
using CaMgr.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CaMgr.Api.Controllers;

public record AutomationRequest(
    string CommonName,
    List<string>? San,
    string? KeyAlgorithm,     // RSA2048 | RSA4096 | ECDSA_P256 (default RSA4096)
    string Template,
    string PfxPassword);

public record AutomationRenewRequest(string SerialNumber, string PfxPassword);

[ApiController]
[Route("api/automation")]
[Authorize]
// issues immediately with no approval step, so this must stay closed to plain Viewer/Auditor
// sessions (they would bypass the approval queue); API tokens are mapped to the Operator role
[RequireRole(AppRole.Operator, AppRole.Admin)]
public sealed class AutomationController(
    SelfServiceCertService selfService,
    CertificateService certs,
    CaDbService db,
    KeyEscrowService escrow,
    AuditService audit) : Controller
{
    private string Caller => User.Identity?.Name ?? "";
    private string Ip => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";

    /// <summary>Requests a new certificate (same pipeline as the UI self-service flow).</summary>
    [HttpPost("certificate")]
    public async Task<IActionResult> RequestCertificate([FromBody] AutomationRequest req)
    {
        var svcReq = new SelfServiceRequest(req.CommonName, req.San ?? [], req.KeyAlgorithm, req.Template, req.PfxPassword);
        var (vRes, vErr) = selfService.Validate(svcReq, requirePfxPassword: true);
        if (vErr.Length > 0) return BadRequest(new { error = vErr });

        var (result, pkcs8, _) = await selfService.GenerateAndSubmitAsync(svcReq);
        if (result.RequestId != 0)
            await escrow.StoreAsync(result.RequestId, pkcs8, req.KeyAlgorithm, Caller);   // persistent escrow (DPAPI at rest)
        await audit.LogAsync("api_request", "automation", result.RequestId.ToString(),
            $"cn={req.CommonName} san={string.Join(",", req.San ?? [])} algo={req.KeyAlgorithm} template={req.Template} -> {result.Disposition}", Caller, Ip,
            success: result.Disposition is 3 or 4 or 5);

        return Ok(new
        {
            requestId = result.RequestId,
            disposition = result.Disposition,
            issued = result.Disposition is 3 or 4,
            pfxBase64 = result.PfxBase64,
            fileName = result.FileNameBase,
            message = result.Message,
        });
    }

    /// <summary>
    /// Re-key renewal: reads the existing certificate (by serial number) and issues a
    /// replacement with the same subject, SAN and template. The old certificate is kept.
    /// </summary>
    [HttpPost("renew")]
    public async Task<IActionResult> Renew([FromBody] AutomationRenewRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.SerialNumber))
            return BadRequest(new { error = "请提供旧证书序列号" });
        if (string.IsNullOrWhiteSpace(req.PfxPassword) || req.PfxPassword.Length < 8)
            return BadRequest(new { error = "请设置新 PFX 密码（至少 8 位）" });

        var serial = req.SerialNumber.Trim().Replace(" ", "").ToUpperInvariant();
        var row = await db.QueryAsync(
            [DbCol.SerialNumber, DbCol.CommonName, DbCol.CertificateTemplate, DbCol.RawCertificate],
            [new ViewRestriction(DbCol.SerialNumber, CaConst.CVR_SEEK_EQ, serial)],
            maxRows: 1);
        var old = row.FirstOrDefault();
        if (old is null) return NotFound(new { error = "旧证书序列号不存在" });

        var der = CaDbService.Bytes(old, DbCol.RawCertificate);
        var cert = CryptoParse.ParseCert(der);
        if (cert is null) return BadRequest(new { error = "旧证书数据无法解析" });

        var template = CaDbService.Str(old, DbCol.CertificateTemplate) ?? "";
        var cn = cert.GetNameInfo(X509NameType.DnsFromAlternativeName, false)
                 ?? cert.GetNameInfo(X509NameType.SimpleName, false)
                 ?? "";
        var sans = new List<string>();
        foreach (var ext in cert.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            sans.AddRange(ext.EnumerateDnsNames());
            sans.AddRange(ext.EnumerateIPAddresses().Select(ip => ip.ToString()));
        }
        sans = sans.Distinct(StringComparer.OrdinalIgnoreCase).Where(x => !string.Equals(x, cn, StringComparison.OrdinalIgnoreCase)).ToList();

        // re-key with the same algorithm family - ML-DSA certs renew as ML-DSA, not RSA
        var keyAlgorithm = cert.PublicKey.Oid?.Value switch
        {
            // ML-DSA OIDs: 2.16.840.1.101.3.4.3.17/18/19 = ML-DSA-44/65/87
            "2.16.840.1.101.3.4.3.17" => "MLDSA44",
            "2.16.840.1.101.3.4.3.18" => "MLDSA65",
            "2.16.840.1.101.3.4.3.19" => "MLDSA87",
            _ => null,
        } ?? (cert.GetECDsaPublicKey() is not null
            ? "ECDSA_P256"
            : (cert.GetRSAPublicKey()?.KeySize ?? 2048) >= 4096 ? "RSA4096" : "RSA2048");

        var request = new SelfServiceRequest(cn, sans, keyAlgorithm, template, req.PfxPassword);
        var (result, pkcs8, _) = await selfService.GenerateAndSubmitAsync(request);
        if (result.RequestId != 0)
            await escrow.StoreAsync(result.RequestId, pkcs8, keyAlgorithm, Caller);   // persistent escrow (DPAPI at rest)

        await audit.LogAsync("api_renew", "automation", result.RequestId.ToString(),
            $"renew of serial={serial} cn={cn} template={template} -> {result.Disposition}", Caller, Ip,
            success: result.Disposition is 3 or 4 or 5);

        return Ok(new
        {
            requestId = result.RequestId,
            disposition = result.Disposition,
            issued = result.Disposition is 3 or 4,
            pfxBase64 = result.PfxBase64,
            fileName = result.FileNameBase,
            renewedFrom = serial,
            message = result.Message,
        });
    }

    /// <summary>Status of a submitted automation request.</summary>
    [HttpGet("status/{requestId}")]
    public async Task<IActionResult> Status(int requestId)
    {
        var d = await certs.DetailAsync(requestId);
        if (d is null) return NotFound(new { error = "请求不存在" });
        return Ok(new
        {
            requestId = d.RequestId,
            disposition = d.Disposition,
            status = d.Status,
            issued = d.Disposition is 3 or 4,
            commonName = d.CommonName,
            template = d.Template,
            notAfter = d.NotAfter,
        });
    }
}
