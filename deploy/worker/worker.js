// Mofumofu 更新代理 Worker
// ---------------------------------------------------------------------------
// 作用：把 GitHub 的 Release 查询与安装包下载搬到 Cloudflare 边缘，
//       解决国内直连 api.github.com / github.com 慢的问题。
//
// 路由：
//   GET /                状态与用法（浏览器打开即可自检）
//   GET /api/<path>      -> https://api.github.com/<path>
//   GET /repos/<path>    -> 同上，省略 /api 前缀的简写
//   GET /dl/<path>       -> https://github.com/<path>（自动跟随 302 到 objects.githubusercontent.com）
//
// 缓存：
//   Release 列表 300s / releases/latest 120s（Cloudflare 边缘 cf.cacheTtl）
//   安装包 7 天（边缘 + 浏览器），Range 断点续传直通
//   任何路径加 ?nocache=1 可绕过边缘缓存
//
// 白名单：只代理 ALLOWED_REPOS 里的仓库，避免变成公开的 GitHub 通用代理
// （同时也是加 GITHUB_TOKEN 之后仍然安全的前提）
//
// 可选 secret：GITHUB_TOKEN（带上后 API 限额 60/h -> 5000/h）

const VERSION = "1.0.0";
const UPSTREAM_UA = "Mofumofu-Update-Proxy/1.0 (+https://project-mofumofu.online)";

const TTL_RELEASES = 300;
const TTL_LATEST = 120;
const TTL_ASSET = 604800;

// 允许代理的仓库（owner/repo，小写比较）。留空数组 = 不限制，不建议。
const ALLOWED_REPOS = ["redstore-noob/mofumofu"];

function repoAllowed(owner, repo) {
  if (!owner || !repo) return false;
  if (ALLOWED_REPOS.length === 0) return true;
  const key = (owner + "/" + repo).toLowerCase();
  return ALLOWED_REPOS.includes(key);
}

function forbidden(owner, repo) {
  return jsonResponse(403, {
    error: "仓库不在代理白名单内",
    repo: owner && repo ? owner + "/" + repo : null,
    allowed: ALLOWED_REPOS,
    hint: "需要放行时修改 worker.js 里的 ALLOWED_REPOS 后重新部署",
  });
}

const CORS_HEADERS = {
  "access-control-allow-origin": "*",
  "access-control-allow-methods": "GET, HEAD, OPTIONS",
  "access-control-allow-headers": "Range, If-None-Match, If-Modified-Since",
  "access-control-expose-headers":
    "content-length, content-range, etag, x-ratelimit-remaining, x-update-proxy",
};

const DOWNLOAD_PREFIX = /^https:\/\/github\.com\//i;
const API_PREFIX = /^https:\/\/api\.github\.com\//i;

function jsonResponse(status, payload, headers = {}) {
  return new Response(JSON.stringify(payload, null, 2) + "\n", {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
      ...CORS_HEADERS,
      ...headers,
    },
  });
}

function helpResponse(host) {
  return jsonResponse(200, {
    name: "mofumofu-update-proxy",
    version: VERSION,
    now: new Date().toISOString(),
    routes: {
      "/api/*": "https://api.github.com/*  （Release 查询，边缘缓存 120~300s）",
      "/repos/*": "https://api.github.com/repos/*  （/api 的简写）",
      "/dl/*": "https://github.com/*  （安装包下载，边缘 + 浏览器缓存 1 年，支持 Range）",
    },
    examples: [
      `https://${host}/api/repos/redstore-noob/Mofumofu/releases/latest`,
      `https://${host}/repos/redstore-noob/Mofumofu/releases`,
      `https://${host}/dl/redstore-noob/Mofumofu/releases/download/<tag>/<file>`,
    ],
    note: "Release JSON 里的 github.com 下载链接会被改写成 /dl/ 代理地址；加 ?nocache=1 可绕过边缘缓存。",
  });
}

// 把 JSON 里的 GitHub 直链改写成经过本 Worker 的地址
function rewriteString(value, host) {
  if (DOWNLOAD_PREFIX.test(value)) return value.replace(DOWNLOAD_PREFIX, `https://${host}/dl/`);
  if (API_PREFIX.test(value)) return value.replace(API_PREFIX, `https://${host}/api/`);
  return null;
}

function rewriteUrls(node, host) {
  let changed = false;
  if (Array.isArray(node)) {
    for (let i = 0; i < node.length; i++) {
      const item = node[i];
      if (typeof item === "string") {
        const replaced = rewriteString(item, host);
        if (replaced !== null) {
          node[i] = replaced;
          changed = true;
        }
      } else if (item && typeof item === "object") {
        if (rewriteUrls(item, host)) changed = true;
      }
    }
    return changed;
  }
  if (node && typeof node === "object") {
    for (const key of Object.keys(node)) {
      const item = node[key];
      if (typeof item === "string") {
        const replaced = rewriteString(item, host);
        if (replaced !== null) {
          node[key] = replaced;
          changed = true;
        }
      } else if (item && typeof item === "object") {
        if (rewriteUrls(item, host)) changed = true;
      }
    }
  }
  return changed;
}

async function handleApi(request, env, url, rest) {
  if (!rest) return jsonResponse(400, { error: "缺少 GitHub API 路径", example: "/api/repos/owner/repo/releases/latest" });

  const segments = rest.split("/");
  if (segments[0] !== "repos" || segments.length < 3) {
    return jsonResponse(403, {
      error: "只代理 Release 相关接口",
      hint: "形如 /api/repos/{owner}/{repo}/releases/latest",
      allowed: ALLOWED_REPOS,
    });
  }
  if (!repoAllowed(segments[1], segments[2])) return forbidden(segments[1], segments[2]);

  // 只放行 Release 相关路径（/releases、/releases/latest、/releases/tags/…、/releases/assets/…）：
  // 即使以后给 Worker 加了 GITHUB_TOKEN，也没有别的接口能用它去读。
  if (segments[3] !== "releases") {
    return jsonResponse(403, {
      error: "只代理 Release 相关接口",
      path: "/" + segments.slice(3).join("/"),
      hint: "形如 /api/repos/{owner}/{repo}/releases 或 /releases/latest",
    });
  }

  const target = new URL("https://api.github.com/" + rest);
  const search = new URLSearchParams(url.search);
  const bypass = search.has("nocache");
  search.delete("nocache");
  target.search = search.toString();

  const headers = {
    "user-agent": UPSTREAM_UA,
    accept: "application/vnd.github+json",
    "x-github-api-version": "2022-11-28",
  };
  if (env && env.GITHUB_TOKEN) headers.authorization = "Bearer " + env.GITHUB_TOKEN;

  const ttl = /\/releases\/latest$/.test(rest) ? TTL_LATEST : TTL_RELEASES;
  const init = { method: request.method, headers };
  if (!bypass) init.cf = { cacheEverything: true, cacheTtl: ttl };

  let upstream;
  try {
    upstream = await fetch(target.toString(), init);
  } catch (err) {
    return jsonResponse(502, { error: "GitHub API 不可达", detail: String(err) });
  }

  const outHeaders = new Headers(CORS_HEADERS);
  outHeaders.set("x-update-proxy", bypass ? "api-bypass" : "api-cached-" + ttl + "s");
  const remaining = upstream.headers.get("x-ratelimit-remaining");
  if (remaining) outHeaders.set("x-ratelimit-remaining", remaining);

  const contentType = upstream.headers.get("content-type") || "";
  if (!contentType.includes("application/json")) {
    outHeaders.set("content-type", contentType || "text/plain; charset=utf-8");
    outHeaders.set("cache-control", "public, max-age=" + ttl);
    return new Response(request.method === "HEAD" ? null : upstream.body, {
      status: upstream.status,
      headers: outHeaders,
    });
  }

  const text = await upstream.text();
  let body = text;
  let rewritten = false;
  try {
    const data = JSON.parse(text);
    rewritten = rewriteUrls(data, url.host);
    if (rewritten) body = JSON.stringify(data);
  } catch {
    // 不是合法 JSON（例如错误页），原样透传
  }

  outHeaders.set("content-type", "application/json; charset=utf-8");
  outHeaders.set("cache-control", "public, max-age=" + ttl);
  if (rewritten) outHeaders.set("x-update-proxy", outHeaders.get("x-update-proxy") + "+rewritten");

  return new Response(request.method === "HEAD" ? null : body, {
    status: upstream.status,
    headers: outHeaders,
  });
}

async function handleDownload(request, url) {
  const rest = url.pathname.slice("/dl/".length);
  if (!rest) return jsonResponse(400, { error: "缺少下载路径", example: "/dl/owner/repo/releases/download/<tag>/<file>" });

  const segments = rest.split("/");
  if (segments.length < 3) return jsonResponse(400, { error: "下载路径至少需要 owner/repo/..." });
  if (!repoAllowed(segments[0], segments[1])) return forbidden(segments[0], segments[1]);

  const search = new URLSearchParams(url.search);
  const bypass = search.has("nocache");
  search.delete("nocache");

  const target = "https://github.com/" + rest + (search.toString() ? "?" + search.toString() : "");
  const init = {
    method: request.method,
    redirect: "follow",
    headers: { "user-agent": UPSTREAM_UA },
  };
  if (!bypass) {
    init.cf = {
      cacheEverything: true,
      cacheTtlByStatus: {
        "200-299": TTL_ASSET,
        "301-302": 120,
        "404": 30,
        "500-599": 0,
      },
    };
  }

  const range = request.headers.get("range");
  if (range) init.headers.range = range;
  const etag = request.headers.get("if-none-match");
  if (etag) init.headers["if-none-match"] = etag;

  let upstream;
  try {
    upstream = await fetch(target, init);
  } catch (err) {
    return jsonResponse(502, { error: "GitHub 下载不可达", detail: String(err) });
  }

  const headers = new Headers(upstream.headers);
  for (const [key, value] of Object.entries(CORS_HEADERS)) headers.set(key, value);
  if (upstream.ok) headers.set("cache-control", "public, max-age=" + TTL_ASSET + ", immutable");
  headers.set("x-update-proxy", bypass ? "download-bypass" : "download");

  return new Response(request.method === "HEAD" ? null : upstream.body, {
    status: upstream.status,
    statusText: upstream.statusText,
    headers,
  });
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (request.method === "OPTIONS") {
      return new Response(null, { status: 204, headers: CORS_HEADERS });
    }
    if (request.method !== "GET" && request.method !== "HEAD") {
      return jsonResponse(405, { error: "只支持 GET / HEAD" }, { allow: "GET, HEAD, OPTIONS" });
    }

    const path = url.pathname;
    if (path === "/" || path === "/health" || path === "/status") return helpResponse(url.host);
    if (path.startsWith("/api/")) return handleApi(request, env, url, path.slice("/api/".length));
    if (path.startsWith("/repos/")) return handleApi(request, env, url, path.slice(1));
    if (path.startsWith("/dl/")) return handleDownload(request, url);

    return jsonResponse(404, {
      error: "未知路径",
      hint: "可用前缀：/api/  /repos/  /dl/ ；打开 / 查看用法",
    });
  },
};
