using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace CaMgr.Api.Data;

public enum AppRole
{
    Viewer = 0,    // 只读+申请：仅本人提交的内容可查；可提交证书申请（需审批）、生成 PGP 密钥
    Operator = 1,  // 操作员：全局可读 + 颁发/拒绝/吊销/CRL发布/审批
    Admin = 2,     // 管理员：全局可读 + 配置/模板/用户管理/审计
    Auditor = 3,   // 审计员：全局可读（含审计日志），无任何操作权限
}

public enum UserSource
{
    Local = 0,
    Ad = 1,
}

public class UserEntity
{
    public int Id { get; set; }
    [MaxLength(128)]
    public string Username { get; set; } = "";
    /// <summary>PBKDF2 hash (base64), null for AD users.</summary>
    public string? PasswordHash { get; set; }
    public UserSource Source { get; set; } = UserSource.Local;
    public AppRole Role { get; set; } = AppRole.Viewer;
    public bool Enabled { get; set; } = true;
    public bool MustChangePassword { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime? LockedUntil { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
    [MaxLength(256)]
    public string? DisplayName { get; set; }
    [MaxLength(128)]
    public string? AdGroups { get; set; } // last known group membership snapshot (comma separated)
}

public class AuditLogEntity
{
    public long Id { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
    [MaxLength(64)]
    public string Action { get; set; } = "";
    [MaxLength(64)]
    public string ObjectType { get; set; } = "";
    [MaxLength(128)]
    public string ObjectId { get; set; } = "";
    [MaxLength(512)]
    public string Detail { get; set; } = "";
    [MaxLength(128)]
    public string Username { get; set; } = "";
    [MaxLength(64)]
    public string Ip { get; set; } = "";
    public bool Success { get; set; } = true;
}

public class SettingEntity
{
    public int Id { get; set; }
    [MaxLength(128)]
    public string Key { get; set; } = "";
    public string? Value { get; set; }
}

public class LoginAttemptEntity
{
    public long Id { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
    [MaxLength(128)]
    public string Username { get; set; } = "";
    [MaxLength(64)]
    public string Ip { get; set; } = "";
    public bool Success { get; set; }
}

public class ApprovalRequestEntity
{
    public int Id { get; set; }
    public string Username { get; set; } = "";       // web user who submitted
    public string Type { get; set; } = "";           // "csr" | "self"
    public string Template { get; set; } = "";
    public string CommonName { get; set; } = "";
    public string SanCsv { get; set; } = "";
    public string KeyAlgorithm { get; set; } = "";
    public string CsrBase64 { get; set; } = "";
    /// <summary>Self-service only: AES-GCM(user PFX password) encrypted PKCS8 key — wiped on reject/first download.</summary>
    public byte[]? KeyBlob { get; set; }
    public string Status { get; set; } = "pending";  // pending | approved | rejected
    public int? RequestId { get; set; }              // CA request id after submission
    public int? Disposition { get; set; }
    public string Comment { get; set; } = "";
    public string DecidedBy { get; set; } = "";
    public DateTime? DecidedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class ApiTokenEntity
{
    public int Id { get; set; }
    [MaxLength(128)]
    public string Name { get; set; } = "";              // machine name / purpose
    [MaxLength(64)]
    public string TokenHash { get; set; } = "";         // SHA256 hex of the plaintext token
    public int Role { get; set; } = (int)AppRole.Operator; // fixed Operator for now
    [MaxLength(128)]
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public bool Enabled { get; set; } = true;
}

public class PgpKeyRecordEntity
{
    public int Id { get; set; }
    [MaxLength(128)]
    public string Username { get; set; } = "";          // who generated it
    [MaxLength(256)]
    public string UserId { get; set; } = "";            // Name <email>
    [MaxLength(64)]
    public string KeyId { get; set; } = "";
    [MaxLength(80)]
    public string Fingerprint { get; set; } = "";
    [MaxLength(32)]
    public string Algorithm { get; set; } = "";
    public int ValidityYears { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    [MaxLength(16)]
    public string Status { get; set; } = "active";      // active | revoked | lost | compromised
    [MaxLength(256)]
    public string Notes { get; set; } = "";
}

public class InventoryItemEntity
{
    public int Id { get; set; }
    [MaxLength(16)]
    public string ItemType { get; set; } = "";          // x509 | pgp | imported
    public long RefId { get; set; }                     // CA requestId / PgpKeyRecord.Id / 0
    [MaxLength(128)]
    public string Identifier { get; set; } = "";        // serial number or key fingerprint
    [MaxLength(256)]
    public string Subject { get; set; } = "";
    [MaxLength(128)]
    public string Owner { get; set; } = "";
    [MaxLength(128)]
    public string AssignedTo { get; set; } = "";
    [MaxLength(16)]
    public string Status { get; set; } = "active";      // active | expired | revoked | retired
    public DateTime IssuedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    [MaxLength(16)]
    public string Source { get; set; } = "";            // ca | generated | imported
    [MaxLength(512)]
    public string Notes { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<AuditLogEntity> AuditLogs => Set<AuditLogEntity>();
    public DbSet<SettingEntity> Settings => Set<SettingEntity>();
    public DbSet<LoginAttemptEntity> LoginAttempts => Set<LoginAttemptEntity>();
    public DbSet<ApprovalRequestEntity> ApprovalRequests => Set<ApprovalRequestEntity>();
    public DbSet<ApiTokenEntity> ApiTokens => Set<ApiTokenEntity>();
    public DbSet<PgpKeyRecordEntity> PgpKeyRecords => Set<PgpKeyRecordEntity>();
    public DbSet<InventoryItemEntity> InventoryItems => Set<InventoryItemEntity>();
    public DbSet<CertKeyEscrowEntity> CertKeyEscrows => Set<CertKeyEscrowEntity>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<UserEntity>().HasIndex(u => u.Username).IsUnique();
        mb.Entity<AuditLogEntity>().HasIndex(a => a.At);
        mb.Entity<AuditLogEntity>().HasIndex(a => a.Action);
        mb.Entity<SettingEntity>().HasIndex(s => s.Key).IsUnique();
        mb.Entity<LoginAttemptEntity>().HasIndex(l => l.Username);
        mb.Entity<ApprovalRequestEntity>().HasIndex(a => a.Status);
        mb.Entity<ApiTokenEntity>().HasIndex(a => a.TokenHash).IsUnique();
        mb.Entity<PgpKeyRecordEntity>().HasIndex(a => a.Fingerprint).IsUnique();
        mb.Entity<InventoryItemEntity>().HasIndex(a => new { a.ItemType, a.Identifier }).IsUnique();
        mb.Entity<CertKeyEscrowEntity>().HasIndex(k => k.RequestId).IsUnique();
    }
}

/// <summary>Persistent key escrow for operator/admin and automation submissions: the PKCS8
/// private key is stored DPAPI(LocalMachine)-encrypted so the deployment kit can always be
/// rebuilt from the certificate detail page. Unlike the approval escrow this is retained.</summary>
public class CertKeyEscrowEntity
{
    public int Id { get; set; }
    public int RequestId { get; set; }              // CA request id (unique - one escrow per request)
    public byte[] KeyBlob { get; set; } = [];       // DPAPI(LocalMachine) encrypted PKCS8
    public string KeyAlgorithm { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
