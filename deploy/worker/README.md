# update-proxy（Mofumofu 更新代理 Worker）

把 GitHub Release 查询与安装包下载搬到 Cloudflare 边缘，缓解国内直连 GitHub 慢的问题。

- 线上地址：https://update.project-mofumofu.online/
- Worker 名：`update-proxy`
- 源码：`worker.js`（单文件，无构建步骤）
- 白名单：只代理 `ALLOWED_REPOS` 里的仓库（当前 `redstore-noob/Mofumofu`）

## 路由

| 路径 | 上游 |
| --- | --- |
| `GET /` | 自检页（版本、允许的仓库、当前时间） |
| `GET /api/repos/<owner>/<repo>/...` | `https://api.github.com/repos/<owner>/<repo>/...` |
| `GET /repos/<owner>/<repo>/...` | 同上（省略 `/api` 的简写） |
| `GET /dl/<owner>/<repo>/...` | `https://github.com/<owner>/<repo>/...`（跟随 302 到对象存储） |

只放行 Release 相关路径（`/releases`、`/releases/latest`、`/releases/tags/…`、`/releases/assets/…`）；
同一仓库的其他接口（contents / issues 等）与别的仓库一律 403，避免变成公开的 GitHub 通用代理
（尤其是加上 `GITHUB_TOKEN` 之后）。

Release JSON 里的 `browser_download_url` 等 github.com 链接会被改写成 `/dl/...`，
所以客户端只要把 API 基址换成 `https://update.project-mofumofu.online`，下载也会自动走代理。

## 缓存策略

| 内容 | 边缘 TTL | 浏览器 |
| --- | --- | --- |
| `releases/latest` | 120s | 120s |
| 其他 API | 300s | 300s |
| 安装包（`/dl/`） | 7 天（`cacheTtlByStatus`） | 7 天 |

- 安装包取 7 天而不是 1 年：GitHub 的 Release 资产是可替换的（同一 URL 重传），
  缓存太久会把旧文件发给用户；换 tag 的新版本本来就是新 URL，不受影响。
- 带 `Range` 的请求原样透传给 GitHub，断点续传不受影响；下载内容流式透传，不进 Worker 内存。
- 任意路径加 `?nocache=1` 可绕过边缘缓存（调试用）。

## 部署

```bash
cd deploy/worker
npx wrangler deploy
```

### 建议加一个 GitHub token

不带 token 时 GitHub API 限额只有 60 次/小时/IP，更新检查高峰可能 403。
在控制台 **Workers & Pages → update-proxy → Settings → Variables and Secrets** 添加
类型为 **Secret** 的 `GITHUB_TOKEN`（只读仓库权限的 PAT 即可）；因为路由已限制在白名单仓库，
这个 token 不会被外部滥用。

## 绑定域名（两种方式，二选一）

### A. 控制台点选

1. Cloudflare 控制台 → **Workers & Pages** → 选中 `update-proxy`
2. **Settings → Domains & Routes → Add → Custom domain**
3. 填 `update.project-mofumofu.online` → **Add domain**
4. Cloudflare 会自动在 `project-mofumofu.online` 这个 zone 里建好 DNS 记录并签发证书，
   状态从 `Initializing` 变 `Active` 即可用（通常几十秒到几分钟）

前提：`project-mofumofu.online` 必须就在**同一个 Cloudflare 账号**下。

### B. 命令行 / API

```bash
npx wrangler deploy   # wrangler.toml 里已有 routes custom_domain
```

或直接走 API：

```
PUT /accounts/{account_id}/workers/domains
{ "environment": "production", "hostname": "update.project-mofumofu.online",
  "service": "update-proxy", "zone_id": "{zone_id}" }
```

> 注意：
> - Worker 自定义域名会自动接管该主机名的 DNS（记录内容为占位的 `100::`），
>   **不要再手动建同名 CNAME**，否则绑定会报 `hostname already has a DNS record`。
> - 域名里不能有下划线，写 `update.project-mofumofu.online` 而不是 `project_mofumofu`。
> - 本机如果之前解析过 NXDOMAIN，需要 `ipconfig /flushdns` 或等路由器 DNS 缓存过期。

## 客户端接入

启动器已内置双线路（`Mofumofu.Launcher/Services/GitHubUpdater.cs`）：

- 设置 → 关于 → **更新来源**：`Cloudflare 代理（推荐）` / `GitHub 直连`，存储值 `proxy` / `github`，默认 `proxy`
- 默认走代理；代理线路被墙、超时或返回异常内容时，自动回退 GitHub 直连并写一条 WARN 日志
- 明确选 `GitHub 直连` 时完全不经过代理

启动器实际请求的就是 `{ProxyBase}/repos/{Repo}/releases?per_page=100&page=1`，
Release JSON 里的下载链接会被 Worker 改写成 `/dl/...`，所以下载也走边缘缓存。
