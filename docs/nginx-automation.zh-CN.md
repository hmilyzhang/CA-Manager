# nginx 证书自动更新指南（CA-Manager API）

> [English](nginx-automation.md) | 简体中文

让 nginx 服务器通过 CA-Manager 的 REST API **自动申请、部署和换发 TLS 证书**，全程无需远程桌面或手工 certreq。配套脚本：仓库 `scripts/nginx-cert-automation.sh`（约 150 行 bash，仅依赖 curl / unzip / openssl）。

## 工作原理

```
nginx 服务器                          CA-Manager（CA 服务器上）
────────────────                     ──────────────────────────
1. POST /api/automation/certificate  ──►  生成密钥对 + 提交 CA（即时颁发）
   （Bearer cam_ Token 认证）        ◄──  requestId + PFX（响应）
2. POST /api/certificates/{rid}/kit  ──►  ZIP 部署包（cer/pem/key/req/inf）
   （输入申请时的 PFX 密码）          ◄──  私钥以 DPAPI 加密保留在服务器，可反复下载
3. 安装 .pem/.key → nginx -t → reload（零停机）
4. 之后每次运行：检查有效期 ──► 临近到期时 POST /api/automation/renew（按旧序列号换发，
   沿用原主题/SAN/模板）──► 回到第 2 步
```

- **换发**按旧证书序列号 re-key：新证书沿用原参数，旧证书保留（可事后吊销）
- 私钥保险库**保留**在服务器上（DPAPI 加密），部署包可随时重建——机器重装也不会丢
- 每一步都记入审计日志（以 Token 名）

## 一次性准备

1. **创建 Token**（CA-Manager 管理员）：用户管理 → API Tokens → 每台机器一个（操作员权限、1 年有效、明文只显示一次）
2. **nginx 服务器上**保存 Token 并安装脚本：

```bash
mkdir -p /etc/ca-manager && chmod 700 /etc/ca-manager
install -m 600 /dev/null /etc/ca-manager/token    # 粘贴 cam_... Token 后保存
curl -O https://你的仓库/raw/main/scripts/nginx-cert-automation.sh
install -m 700 nginx-cert-automation.sh /usr/local/bin/
```

## 使用

```bash
nginx-cert-automation.sh \
    --api https://ca-manager.corp.local:8443 \
    --cn www.example.com \
    --san www.example.com --san 10.0.0.5 \
    [--template WebServer] [--key-alg RSA2048] [--days 30] [--dry-run]
```

| 参数 | 默认 | 说明 |
|------|------|------|
| `--api` | 必填 | CA-Manager 基地址 |
| `--cn` | 必填 | 证书通用名称（CN） |
| `--san` | 空 | 附加 SAN（可重复多次：域名或 IP） |
| `--template` | WebServer | CA 模板名 |
| `--key-alg` | RSA2048 | RSA2048 / RSA4096 / ECDSA_P256 |
| `--days` | 30 | 剩余有效期低于该天数时才换发 |
| `--state-dir` | /etc/ca-manager | 状态目录（requestId / PFX 密码 / CA 证书） |
| `--cert-dir` | /etc/nginx/ssl | nginx 证书安装目录 |
| `--reload-cmd` | nginx -s reload | 重载命令 |
| `--dry-run` | — | 只演练：不写 nginx 目录、不 reload |

> **模板要求**：nginx 自动化的证书必须来自"**在请求中提供**"（Supply in the request）主题的模板（如复制 WebServer 模板）。
> AD 构建主题的模板（如 User）会忽略请求的 CN/SAN，签出的证书主题是申请者自己的 AD 身份——本脚本按扩展名提取 kit 内容并统一改名安装，但 SAN 不会生效。

**脚本自动完成**：申请（首次）或按序列号换发（到期前）→ 轮询签发 → 下载 ZIP 部署包 → 安装 `.pem`/`.key`/`fullchain` → `nginx -t` → reload。状态文件（requestId、PFX 密码）保存在状态目录（chmod 700/600）。

## nginx 配置

```nginx
server {
    listen 443 ssl;
    server_name www.example.com;

    ssl_certificate     /etc/nginx/ssl/www.example.com-fullchain.pem;  # 叶子 + CA 链
    ssl_certificate_key /etc/nginx/ssl/www.example.com.key;             # PKCS#8 PEM（未加密，chmod 600）
}
```

## 定时自动续期

```bash
echo '0 3 1 * * root /usr/local/bin/nginx-cert-automation.sh --api https://ca-manager.corp.local:8443 --cn www.example.com --san www.example.com >/var/log/nginx-cert.log 2>&1' > /etc/cron.d/ca-manager-cert
```

每月 1 日 03:00 运行：未到期直接退出；临近到期自动换发 + 重载。建议阈值 30 天、每月跑一次作为兜底。

## 安全注意事项

- Token 文件与状态目录 **600/700**；Token 泄露请立即在 用户管理 → API Tokens 吊销
- 每台机器独立 Token；机器退役时吊销对应 Token
- `.key` 为未加密 PEM——安装目录权限 600；ZIP 内的 PFX 受申请密码保护
- 换发后旧证书**保留**，可按需在证书管理页手动吊销
- 服务账号需有模板的 Read+Enroll 权限（否则申请被 policy 拒绝——见部署文档）

## 常见问题

| 现象 | 原因 |
|------|------|
| HTTP 401 invalid or expired API token | Token 错误/过期/被吊销 |
| HTTP 403 | Token 权限不足（检查角色/是否被吊销） |
| disposition 2（被拒绝） | 服务账号无模板 Read+Enroll 权限，或模板未在 CA 启用 |
| kit 下载 400「该证书托管了私钥，请输入…密码」 | 正常：脚本会自动携带 PFX 密码；手工调用时需要带上 |
| nginx -t 失败 | 检查证书/私钥路径与格式（脚本失败时保留旧配置） |

## 相关文档

- [API 文档页](../README.md)（内置 `/apidocs` 页面有全部端点）
- [自动化 API 概览](operations.md#machine-automation-api-tokens)
- [运维手册](operations.md)
