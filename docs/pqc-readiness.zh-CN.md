# PQC 就绪指南 / PQC Readiness

> 简体中文 | [English](pqc-readiness.md)

CA-Manager 的后量子密码（PQC）支持现状——分层说明，以及启用 ML-DSA 证书所需的全部内容。

## 各层现状

| 层 | 算法 | 量子安全？ | 状态 |
|----|------|-----------|------|
| 对称加密（托管、Cookie、部署包） | AES-256-GCM、SHA-384/512 | ✅ 已安全 | 无需改动 |
| 密码哈希 / Token 哈希 | PBKDF2-SHA256、SHA-256 | ✅ 可接受 | 无需改动 |
| **TLS 传输** | OS 提供（schannel / OpenSSL） | ⚠️ 启用混合 | Server 2025：安装 KB5099536（2026-07），通过 GPO 启用混合 ML-KEM 组。OpenSSL 3.5+ 默认开启 X25519MLKEM768 |
| **X.509 证书** | RSA / ECDSA（经典） | ❌ 经典 | 本版本起支持 ML-DSA（见下）——签发需要 ML-DSA CA 层级 |
| **OpenPGP 密钥** | Ed25519/X25519、RSA | ❌ 经典 | 受阻：BouncyCastle C# 未实现 RFC 9980（OpenPGP PQC）——issue [#714](https://github.com/bcgit/bc-csharp/issues/714) |

## ML-DSA 证书（FIPS 204）——CA-Manager 做了什么

从本版本起，自助提交与自动化 API 接受后量子签名算法 **ML-DSA-44 / ML-DSA-65 / ML-DSA-87**：

- 服务器用 .NET 10（`MLDsa.GenerateKey`）生成 ML-DSA 密钥对，构建 PKCS#10 CSR
  （`CertificateRequest(subject, MLDsa)`，纯 ML-DSA 签名、无外部哈希），带 SAN + EKU 扩展
- 私钥托管（DPAPI 加密、保留），ZIP 部署包含 `.key` + `.pfx`
- 包内 certreq INF 与 AD CS ML-DSA 模板要求完全一致：`ProviderName = "ML-DSA:65#Microsoft
  Software Key Storage Provider"`、`KeyAlgorithm`、`HashAlgorithm = NoHash`、`KeySpec =
  AT_SIGNATURE`、`KeyUsage = 0x80`（仅签名——ML-DSA 模板必须排除密钥交换/加密）
- 续期时 ML-DSA 证书按 ML-DSA 换发（不会静默降级成 RSA）

显示：PQC 公钥显示参数集名（ML-DSA-44/65/87）；签名算法 OID 正常解析。CSR 密钥位宽对 PQC 显示"—"（优雅降级）。

## 需要您提供的内容（基础设施）

微软对 AD CS 中 ML-DSA 的要求（Phase 1，截至 2026）：

1. **新建 ML-DSA CA 层级**——ML-DSA CA 不能就地迁移；并行新建：`Install-AdcsCertificationAuthority -KeyLength 20736 -HashAlgorithm NoHash -CryptoProviderName "ML-DSA:87#Microsoft Software Key Storage Provider"`
2. **CA 运行 Windows Server 2025 且已装 KB5087539（2026-05）或更新**
3. **模板**：certtmpl.msc 复制模板 → 兼容性 = Windows Server 2008+（让 CNG 提供程序出现）→ 请求处理用途 = **签名** → 加密 = **密钥存储提供程序**、算法 **ML-DSA:44/65/87** → 密钥用法排除加密；EKU 排除 EFS/安全邮件
4. **客户端**：Windows 11 26H2，或 24H2/25H2 + KB5067036+（旧版 Windows 无法使用 ML-DSA 证书）
5. 给 CA-Manager 服务计算机账号授予 ML-DSA 模板的 **Read+Enroll**

在该层级建立之前，ML-DSA 提交会被 CA-Manager 正常受理但 CA 会拒绝——属预期行为。

## 阶段路线 / 阶段

| 阶段 | 项 | 状态 |
|-------|------|--------|
| 1 | ML-DSA 提交管线（本版本） | ✅ 完成 |
| 1 | PQC 就绪面板 + 模板扫描 | ✅ 完成 |
| 2 | ML-DSA 签发端到端验证 | ⏳ 需 ML-DSA CA 层级 |
| 2 | ML-KEM 注册 | ⏳ 微软 Phase 2（未提供） |
| — | OpenPGP PQC（RFC 9980） | ⛔ 受阻于 BouncyCastle [#714](https://github.com/bcgit/bc-csharp/issues/714) |

## 参考

- [.NET 10 中的后量子密码](https://devblogs.microsoft.com/dotnet/post-quantum-cryptography-in-dotnet)
- [AD CS PQC 概述](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/post-quantum-cryptography-overview)
- [AD CS 中的 ML-DSA](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/ml-dsa-overview)
- [配置 ML-DSA 模板](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/configure-ml-dsa-certificate-templates)
- [配置 ML-DSA CA](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/configure-ml-dsa-certification-authority)
- [RFC 9980（OpenPGP PQC）](https://datatracker.ietf.org/doc/rfc9980/)
- [BouncyCastle issue #714](https://github.com/bcgit/bc-csharp/issues/714)
