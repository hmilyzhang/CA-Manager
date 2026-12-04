using System.Security.Cryptography;
using CaMgr.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace CaMgr.Api.Services;

/// <summary>
/// Persistent key escrow for operator/admin and automation submissions: the generated PKCS8
/// private key is stored DPAPI(LocalMachine)-encrypted so the deployment kit on the certificate
/// detail page can always include the private key/PFX. Unlike the approval escrow this is
/// retained - the kit can be rebuilt as often as needed.
/// </summary>
public sealed class KeyEscrowService(IDbContextFactory<AppDbContext> dbf, ILogger<KeyEscrowService> log)
{
    /// <summary>Stores (or refreshes) the escrowed PKCS8 for a request, DPAPI-encrypted at rest.</summary>
    public async Task StoreAsync(int requestId, byte[] pkcs8, string keyAlgorithm, string createdBy)
    {
        var protected_ = ProtectedData.Protect(pkcs8, System.Text.Encoding.UTF8.GetBytes($"cakyescrow:{requestId}"), DataProtectionScope.LocalMachine);
        await using var db = await dbf.CreateDbContextAsync();
        var existing = await db.CertKeyEscrows.FirstOrDefaultAsync(k => k.RequestId == requestId);
        if (existing is not null)
        {
            existing.KeyBlob = protected_;
            existing.KeyAlgorithm = keyAlgorithm;
            existing.CreatedBy = createdBy;
            existing.CreatedAt = DateTime.UtcNow;
        }
        else
        {
            db.CertKeyEscrows.Add(new CertKeyEscrowEntity
            {
                RequestId = requestId,
                KeyBlob = protected_,
                KeyAlgorithm = keyAlgorithm,
                CreatedBy = createdBy,
                CreatedAt = DateTime.UtcNow,
            });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Returns the decrypted PKCS8 and its key algorithm for a request, or nulls when
    /// nothing is escrowed. Throws CryptographicException when the machine-scope key cannot
    /// decrypt the blob (e.g. the data directory was moved to another machine).</summary>
    public async Task<(byte[]? Pkcs8, string KeyAlgorithm)> GetAsync(int requestId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var row = await db.CertKeyEscrows.AsNoTracking().FirstOrDefaultAsync(k => k.RequestId == requestId);
        if (row is null) return (null, "");
        try
        {
            return (ProtectedData.Unprotect(row.KeyBlob, System.Text.Encoding.UTF8.GetBytes($"cakyescrow:{requestId}"), DataProtectionScope.LocalMachine), row.KeyAlgorithm);
        }
        catch (CryptographicException ex)
        {
            log.LogError(ex, "cannot decrypt the escrowed key for request {RequestId} (machine-scope DPAPI mismatch)", requestId);
            throw new InvalidOperationException("托管的私钥无法在当前机器上解密（DPAPI 上下文不匹配）");
        }
    }

    public async Task<bool> ExistsAsync(int requestId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.CertKeyEscrows.AnyAsync(k => k.RequestId == requestId);
    }
}
