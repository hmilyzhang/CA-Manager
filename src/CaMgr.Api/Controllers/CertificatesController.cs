using CaMgr.Api.CaInterop;
using CaMgr.Api.Data;
using CaMgr.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Text;

namespace CaMgr.Api.Controllers;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class RequireRoleAttribute(params AppRole[] allowed) : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext ctx)
    {
        var roleStr = ctx.HttpContext.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
        if (!Enum.TryParse<AppRole>(roleStr, out var role) || !allowed.Contains(role))
            ctx.Result = new JsonResult(new { error = "权限不足" }) { StatusCode = 403 };
    }
}

public record RevokeRequest(string SerialNumber, int Reason, DateTime? EffectiveFrom, string? ConfirmSerial);
public record BatchRevokeRequest(string Target, List<string>? Serials, int Reason, DateTime? EffectiveFrom);

[ApiController]
[Route("api/certificates")]
[Authorize]
public sealed class CertificatesController(
    CertificateService certs,
    CaDbService db,
    CaAdminService admin,
    ApprovalService approvals,
    KeyEscrowService escrow,
    AuditService audit) : Controller
{
    private string Ip => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
    private string User_ => User.Identity?.Name ?? "";
    private AppRole Role =>
        Enum.TryParse<AppRole>(User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value, out var r) ? r : AppRole.Viewer;

    /// <summary>Viewers only see certificates originating from their own approved submissions.</summary>
    private async Task<HashSet<int>?> OwnedScopeAsync()
        => Role == AppRole.Viewer ? await approvals.GetOwnedRequestIdsAsync(User_) : null;

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string status = "all",
        [FromQuery] string? keyword = null,
        [FromQuery] string? serial = null,
        [FromQuery] string? template = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int limit = 50,
        [FromQuery] int page = 1,
        [FromQuery] int expiringDays = 30)
    {
        if (!Enum.TryParse<CertStatusFilter>(status, true, out var st)) st = CertStatusFilter.All;
        limit = Math.Clamp(limit, 1, 200);
        var scope = await OwnedScopeAsync();
        var result = await certs.ListAsync(st, keyword, serial, template, from?.ToUniversalTime(), to?.ToUniversalTime(), limit, page, expiringDays, scope);
        return Ok(result);
    }

    [HttpGet("{requestId}")]
    public async Task<IActionResult> Detail(int requestId)
    {
        var scope = await OwnedScopeAsync();
        if (scope is not null && !scope.Contains(requestId)) return Forbid();
        var d = await certs.DetailAsync(requestId);
        return d is null ? NotFound(new { error = "请求不存在" }) : Ok(d);
    }

    public record KitDownloadRequest(string? Password);

    /// <summary>One-time-free ZIP deployment kit from the certificate detail page: certificate
    /// (cer/pem), the original CSR (req), a synthesized certreq INF and a README. When a private
    /// key escrow exists for the request (operator/automation submissions are retained), the kit
    /// also includes the key (PKCS#8 PEM) and a PFX - the caller must supply the submission PFX
    /// password to decrypt it; the escrow itself is retained and can be downloaded again.</summary>
    [HttpPost("{requestId:int}/kit")]
    public async Task<IActionResult> DownloadKit(int requestId, [FromBody] KitDownloadRequest req)
    {
        var scope = await OwnedScopeAsync();
        if (scope is not null && !scope.Contains(requestId)) return Forbid();
        var d = await certs.DetailAsync(requestId);
        if (d?.RawDerBase64 is null) return NotFound(new { error = "该请求没有已颁发的证书" });
        var der = Convert.FromBase64String(d.RawDerBase64);

        byte[]? pkcs8 = null;
        var keyAlgorithm = d.PublicKeyAlgorithm ?? "RSA";
        if (await escrow.ExistsAsync(requestId))
        {
            if (string.IsNullOrWhiteSpace(req?.Password))
                return BadRequest(new { error = "该证书托管了私钥，请输入申请时设置的 PFX 密码以打包私钥/PFX" });
            try
            {
                (pkcs8, keyAlgorithm) = await escrow.GetAsync(requestId);
            }
            catch (Exception ex) { return BadRequest(new { error = ex.Message }); }
        }

        var csrRow = await db.GetRowAsync(requestId, [DbCol.RawRequest]);
        var csrDer = CaDbService.Bytes(csrRow, DbCol.RawRequest);

        var inf = SelfServiceCertService.BuildRequestInf(
            d.CommonName ?? $"cert-{requestId}",
            SelfServiceCertService.BuildSanAttribute(d.CommonName ?? "", d.San ?? []),
            keyAlgorithm,
            d.Template,
            d.Csr?.Subject);
        var baseName = System.Text.RegularExpressions.Regex.Replace(
            d.CommonName ?? $"cert-{requestId}", "[^A-Za-z0-9._-]", "-");
        var intro = $"CA-Manager certificate deployment kit - request #{requestId} - {d.CommonName ?? d.Subject} (issued {d.NotBefore:yyyy-MM-dd})";
        var zip = SelfServiceCertService.BuildKitZip(baseName, der, keyAlgorithm, csrDer,
            pkcs8, req?.Password, inf, intro,
            ("Key escrow", pkcs8 is not null
                ? "retained on the server (DPAPI-encrypted) - the kit can be downloaded again"
                : "none for this request"));
        await audit.LogAsync("cert_kit", "certificate", requestId.ToString(), $"file={baseName}-kit.zip", User_, Ip);
        return File(zip, "application/zip", $"{baseName}-kit.zip");
    }



    [HttpGet("{requestId}/download")]
    public async Task<IActionResult> Download(int requestId, [FromQuery] string format = "cer")
    {
        var scope = await OwnedScopeAsync();
        if (scope is not null && !scope.Contains(requestId)) return Forbid();
        var d = await certs.DetailAsync(requestId);
        if (d?.RawDerBase64 is null) return NotFound(new { error = "该请求没有已颁发的证书" });
        var der = Convert.FromBase64String(d.RawDerBase64);
        var name = $"cert-{requestId}-{d.SerialNumber}";
        return format.ToLowerInvariant() switch
        {
            "pem" => File(Encoding.ASCII.GetBytes(d.Pem ?? ""), "application/x-pem-file", $"{name}.pem"),
            _ => File(der, "application/x-x509-ca-cert", $"{name}.cer"),
        };
    }

    [HttpGet("export")]
    public async Task<IActionResult> ExportCsv(
        [FromQuery] string status = "all", [FromQuery] string? keyword = null,
        [FromQuery] string? serial = null, [FromQuery] string? template = null,
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null)
    {
        if (!Enum.TryParse<CertStatusFilter>(status, true, out var st)) st = CertStatusFilter.All;
        var scope = await OwnedScopeAsync();
        var result = await certs.ListAsync(st, keyword, serial, template, from?.ToUniversalTime(), to?.ToUniversalTime(), 5000, expiringDays: 30, restrictRequestIds: scope);

        var sb = new StringBuilder();
        sb.AppendLine("RequestId,CommonName,SerialNumber,Status,Template,Requester,NotBefore,NotAfter,RevokedAt,RevokedReason");
        foreach (var c in result.Items)
        {
            static string Esc(string? s) => s is null ? "" : "\"" + s.Replace("\"", "\"\"") + "\"";
            sb.AppendLine(string.Join(",",
                c.RequestId, Esc(c.CommonName), Esc(c.SerialNumber), c.Status, Esc(c.Template),
                Esc(c.Requester),
                Esc(c.NotBefore?.ToString("yyyy-MM-dd HH:mm:ss")), Esc(c.NotAfter?.ToString("yyyy-MM-dd HH:mm:ss")),
                Esc(c.RevokedAt?.ToString("yyyy-MM-dd HH:mm:ss")), Esc(CertificateService.RevocationReasonText(c.RevokedReason))));
        }
        return File(Encoding.UTF8.GetBytes("\uFEFF" + sb), "text/csv", $"certificates-{DateTime.Now:yyyyMMdd-HHmm}.csv");
    }

    [HttpPost("{requestId}/revoke")]
    [RequireRole(AppRole.Operator, AppRole.Admin)]
    public async Task<IActionResult> Revoke(int requestId, [FromBody] RevokeRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.ConfirmSerial) ||
            !string.Equals(req.ConfirmSerial.Trim(), req.SerialNumber?.Trim(), StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "确认序列号不匹配，请在确认框中输入完整序列号" });

        if (req.Reason is not (>= 0 and (1 or 2 or 3 or 4 or 5 or 6 or 0 or 8)))
            return BadRequest(new { error = "无效的吊销原因" });

        try
        {
            await admin.RevokeCertificateAsync(req.SerialNumber.Trim(), req.Reason, req.EffectiveFrom);
            await audit.LogAsync(AuditActions.Revoke, "certificate", req.SerialNumber,
                $"request={requestId} reason={CertificateService.RevocationReasonText(req.Reason)} effective={req.EffectiveFrom:yyyy-MM-dd}", User_, Ip);
            return Ok(new { message = "证书已吊销，新 CRL 发布后生效" });
        }
        catch (Exception ex)
        {
            await audit.LogAsync(AuditActions.Revoke, "certificate", req.SerialNumber, ex.Message, User_, Ip, success: false);
            return BadRequest(new { error = CaError.Describe(ex) });
        }
    }

    [HttpPost("{requestId}/unrevoke")]
    [RequireRole(AppRole.Operator, AppRole.Admin)]
    public async Task<IActionResult> Unrevoke(int requestId, [FromQuery] string? serial = null)
    {
        var detail = await certs.DetailAsync(requestId);
        if (detail is null) return NotFound(new { error = "请求不存在" });
        if (detail.RevokedReason != CaConst.CRL_REASON_CERTIFICATE_HOLD)
            return BadRequest(new { error = "只有 certificateHold（证书冻结）原因吊销的证书才能取消吊销" });
        try
        {
            await admin.RevokeCertificateAsync(detail.SerialNumber!, CaConst.CRL_REASON_UNREVOKE, null);
            await audit.LogAsync(AuditActions.Unrevoke, "certificate", detail.SerialNumber, $"request={requestId}", User_, Ip);
            return Ok(new { message = "已取消吊销" });
        }
        catch (Exception ex)
        {
            await audit.LogAsync(AuditActions.Unrevoke, "certificate", detail.SerialNumber ?? serial, ex.Message, User_, Ip, success: false);
            return BadRequest(new { error = CaError.Describe(ex) });
        }
    }

    /// <summary>
    /// Batch revocation. Target "selected" revokes the given serials; "expired" revokes
    /// every issued-but-past-expiry certificate that was never revoked.
    /// </summary>
    [HttpPost("batch-revoke")]
    [RequireRole(AppRole.Operator, AppRole.Admin)]
    public async Task<IActionResult> BatchRevoke([FromBody] BatchRevokeRequest req)
    {
        List<string> serials;
        switch (req.Target)
        {
            case "selected":
                serials = (req.Serials ?? [])
                    .Select(x => x.Trim().Replace(" ", "").ToUpperInvariant())
                    .Where(x => x.Length > 0).Distinct().ToList();
                if (serials.Count == 0) return BadRequest(new { error = "未选择任何证书" });
                if (serials.Count > 2000) return BadRequest(new { error = "单批最多 2000 张，请分批操作" });
                break;
            case "expired":
                serials = await certs.ExpiredNotRevokedSerialsAsync();
                if (serials.Count == 0) return Ok(new { requested = 0, revoked = 0, skipped = 0, failures = Array.Empty<object>(), message = "没有已过期未吊销的证书" });
                break;
            default:
                return BadRequest(new { error = "目标无效" });
        }

        int revoked = 0, failed = 0;
        var failures = new List<object>();
        foreach (var serial in serials)
        {
            try
            {
                await admin.RevokeCertificateAsync(serial, req.Reason, req.EffectiveFrom);
                revoked++;
                await audit.LogAsync(AuditActions.Revoke, "certificate", serial,
                    $"batch target={req.Target} reason={CertificateService.RevocationReasonText(req.Reason)}", User_, Ip);
            }
            catch (Exception ex)
            {
                failed++;
                var err = ex.Message;
                failures.Add(new { serial, error = err });
                await audit.LogAsync(AuditActions.Revoke, "certificate", serial, err, User_, Ip, success: false);
            }
        }

        return Ok(new { requested = serials.Count, revoked, failed, failures });
    }
}
