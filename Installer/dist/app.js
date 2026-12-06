/* Mofumofu 安装器 — 前端逻辑
 *
 * 约定：
 *   - 界面文案统一走 dict 字典（HTML 里用 data-i18n / data-i18n-title 标记）
 *   - 主题写在 <html data-theme>，语言写在 <html lang>
 *   - 与 Tauri 后端通信用 window.__TAURI__；直接在浏览器里打开时降级为 mock，
 *     方便只调界面不打包
 */

const LANG_KEY = "mofumofu.installer.lang";
const THEME_KEY = "mofumofu.installer.theme";
const FALLBACK_LANG = "zh-CN";

const dict = {
  "zh-CN": {
    "app.title": "Mofumofu 安装器",
    "cap.lang": "切换语言",
    "cap.theme": "切换主题",
    "cap.minimize": "最小化",
    "cap.close": "关闭",

    "license.title": "许可协议",
    "license.agree": "我已阅读并同意许可协议",
    "license.hint.scroll": "请滚动阅读至底部",
    "license.hint.ok": "已阅读至底部",
    "license.switch.toOriginal": "查看英文原文",
    "license.switch.toTranslated": "查看中文译文",
    "license.missing": "未能读取许可文本（缺少 dist/license.js），请运行 python scripts/sync_license.py。",

    "path.title": "选择安装位置",
    "path.lead": "软件将安装到以下目录，你也可以点击浏览进行更改。",
    "path.label": "安装目录",
    "path.browse": "浏览…",
    "path.need": "所需空间",
    "path.free": "可用空间",
    "path.spaceLabel": "磁盘占用",
    "path.err.empty": "请输入安装目录",
    "path.err.absolute": "请输入完整的绝对路径，例如 C:\\Program Files\\Mofumofu",
    "path.err.illegal": "路径中包含非法字符",
    "path.err.trailing": "路径不能以空格或句点结尾",
    "path.err.long": "路径过长",

    "install.title": "正在安装",
    "install.lead": "请稍候，我们正在为你配置 Mofumofu…",
    "install.failedTitle": "安装失败",
    "install.failedLead": "安装过程中出现了问题，你可以重试或返回上一步修改安装目录。",
    "install.progressLabel": "安装进度",

    "status.preparing": "正在准备…",
    "status.checkDir": "检查安装目录…",
    "status.copy": "复制程序文件…",
    "status.uninstaller": "写入卸载程序…",
    "status.elevated": "等待管理员授权…",
    "status.cleanup": "清理旧版本文件…",
    "status.register": "注册卸载信息…",
    "status.shortcut": "创建快捷方式…",
    "status.done": "安装完成",
    "status.demo": "演示模式：未找到 payload，未安装任何文件",

    "done.title": "安装完成",
    "done.lead": "Mofumofu 已经准备就绪，现在就可以开始使用了。",
    "done.path": "安装位置",
    "done.version": "版本",
    "done.launch": "安装完成后立即启动 Mofumofu",

    "btn.back": "上一步",
    "btn.next": "下一步",
    "btn.start": "开始安装",
    "btn.installing": "安装中…",
    "btn.retry": "重试",
    "btn.finish": "完成",

    "error.unknown": "未知错误",
  },
  "en-US": {
    "app.title": "Mofumofu Installer",
    "cap.lang": "Switch language",
    "cap.theme": "Switch theme",
    "cap.minimize": "Minimize",
    "cap.close": "Close",

    "license.title": "License Agreement",
    "license.agree": "I have read and agree to the license agreement",
    "license.hint.scroll": "Scroll to the bottom to continue",
    "license.hint.ok": "Read to the end",
    "license.switch.toOriginal": "View English original",
    "license.switch.toTranslated": "View Chinese translation",
    "license.missing": "License text unavailable (dist/license.js missing). Run python scripts/sync_license.py.",

    "path.title": "Choose install location",
    "path.lead": "Mofumofu will be installed to the folder below. Use Browse to change it.",
    "path.label": "Install folder",
    "path.browse": "Browse…",
    "path.need": "Required",
    "path.free": "Available",
    "path.spaceLabel": "Disk usage",
    "path.err.empty": "Please enter an install folder",
    "path.err.absolute": "Enter a full absolute path, for example C:\\Program Files\\Mofumofu",
    "path.err.illegal": "The path contains invalid characters",
    "path.err.trailing": "The path cannot end with a space or a period",
    "path.err.long": "The path is too long",

    "install.title": "Installing",
    "install.lead": "One moment while we set up Mofumofu for you…",
    "install.failedTitle": "Installation failed",
    "install.failedLead": "Something went wrong. You can retry, or go back and change the install folder.",
    "install.progressLabel": "Installation progress",

    "status.preparing": "Preparing…",
    "status.checkDir": "Checking install folder…",
    "status.copy": "Copying files…",
    "status.uninstaller": "Writing uninstaller…",
    "status.elevated": "Waiting for administrator approval…",
    "status.cleanup": "Removing old files…",
    "status.register": "Registering uninstall entry…",
    "status.shortcut": "Creating shortcuts…",
    "status.done": "Installation complete",
    "status.demo": "Demo mode: no payload found, nothing installed",

    "done.title": "Installation complete",
    "done.lead": "Mofumofu is ready, you can start using it now.",
    "done.path": "Install location",
    "done.version": "Version",
    "done.launch": "Launch Mofumofu right after installation",

    "btn.back": "Back",
    "btn.next": "Next",
    "btn.start": "Install",
    "btn.installing": "Installing…",
    "btn.retry": "Retry",
    "btn.finish": "Finish",

    "error.unknown": "Unknown error",
  },
};

/** 后端（Rust）发来的进度文案是固定中文，这里映射到字典 key；识别不了就原样显示 */
const BACKEND_STATUS = {
  "正在准备…": "status.preparing",
  "检查安装目录…": "status.checkDir",
  "复制程序文件…": "status.copy",
  "写入卸载程序…": "status.uninstaller",
  "等待管理员授权…": "status.elevated",
  "清理旧版本文件…": "status.cleanup",
  "注册卸载信息…": "status.register",
  "创建快捷方式…": "status.shortcut",
  "安装完成": "status.done",
  "演示模式：未找到 payload，未安装任何文件": "status.demo",
};

const app = {
  step: 0,
  agreed: false,
  licenseRead: false,
  licenseOriginal: false,
  path: "C:\\Program Files\\Mofumofu",
  busy: false,
  failed: false,
  version: "2.4.0",
  lang: FALLBACK_LANG,
  theme: "dark",
  status: { key: null, raw: "" },
};

let el = null;
let diskTimer = 0;
let gateTimer = 0;
let layoutFrame = 0;

const byId = (id) => document.getElementById(id);

function collectElements() {
  el = {
    stage: byId("stage"),
    panel: byId("panel"),
    views: Array.from(document.querySelectorAll(".view")),
    back: byId("back"),
    next: byId("next"),
    minimize: byId("win-min"),
    close: byId("win-close"),
    langToggle: byId("lang-toggle"),
    langLabel: byId("lang-toggle-label"),
    themeToggle: byId("theme-toggle"),
    license: byId("license"),
    licenseSwitch: byId("license-switch"),
    licenseHint: byId("license-hint"),
    agree: byId("agree"),
    pathInput: byId("install-path"),
    pathError: byId("path-error"),
    browse: byId("browse"),
    needSpace: byId("need-space"),
    freeSpace: byId("free-space"),
    spaceProgress: byId("space-progress"),
    spaceFill: byId("space-fill"),
    percent: byId("percent"),
    installTitle: byId("install-title"),
    installLead: byId("install-lead"),
    progressBox: byId("progress-box"),
    installProgress: byId("install-progress"),
    progressFill: byId("progress-fill"),
    status: byId("status"),
    installError: byId("install-error"),
    errorMsg: byId("error-msg"),
    sumPath: byId("sum-path"),
    doneWarning: byId("done-warning"),
    sumVersion: byId("sum-version"),
    launch: byId("launch"),
  };
}

/* ---------- 基础工具 ---------- */

const store = {
  get(key, fallback) {
    try {
      return localStorage.getItem(key) || fallback;
    } catch (error) {
      return fallback;
    }
  },
  set(key, value) {
    try {
      localStorage.setItem(key, value);
    } catch (error) {
      /* 隐私模式下 localStorage 不可用，忽略即可 */
    }
  },
};

function tr(key) {
  const table = dict[app.lang] || dict[FALLBACK_LANG];
  let text = table[key];
  if (text === undefined) text = dict[FALLBACK_LANG][key];
  if (text === undefined) return key;
  return text;
}

function escapeHtml(text) {
  return String(text)
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;");
}

function formatBytes(bytes) {
  if (!bytes || bytes <= 0) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let value = bytes;
  let index = 0;
  while (value >= 1024 && index < units.length - 1) {
    value /= 1024;
    index += 1;
  }
  return `${value >= 100 || index < 2 ? Math.round(value) : value.toFixed(1)} ${units[index]}`;
}

function pickLang() {
  const saved = store.get(LANG_KEY, "");
  if (saved && dict[saved]) return saved;
  return (navigator.language || "").toLowerCase().startsWith("zh") ? "zh-CN" : "en-US";
}

function pickTheme() {
  const saved = store.get(THEME_KEY, "");
  return saved === "light" || saved === "dark" ? saved : "dark";
}

/* ---------- 与后端通信 ---------- */

const native = typeof window.__TAURI__ !== "undefined";

function invoke(command, args) {
  if (native) return window.__TAURI__.core.invoke(command, args);
  return Promise.resolve(mock(command, args));
}

function listen(event, handler) {
  if (native) return window.__TAURI__.event.listen(event, handler);
  return Promise.resolve(() => {});
}

function mock(command, args) {
  switch (command) {
    case "app_info":
      return {
        name: "Mofumofu",
        version: "2.4.0",
        publisher: "Mofumofu Project",
        install_dir: null,
      };
    case "default_install_path":
      return "C:\\Program Files\\Mofumofu";
    case "disk_info":
      return { free_bytes: 92800000000, total_bytes: 512000000000, required_bytes: 260046848 };
    case "browse_folder":
      return null;
    case "start_install": {
      let value = 0;
      const timer = setInterval(() => {
        value = Math.min(100, value + 4);
        const key =
          value < 20 ? "status.checkDir"
          : value < 60 ? "status.copy"
          : value < 80 ? "status.register"
          : value < 100 ? "status.shortcut"
          : "status.done";
        setProgress(value, key);
        if (value >= 100) {
          clearInterval(timer);
          setTimeout(() => handleFinished({ success: true, message: "" }), 260);
        }
      }, 120);
      return null;
    }
    default:
      return null;
  }
}

/* ---------- 语言与主题 ---------- */

function applyTheme() {
  document.documentElement.dataset.theme = app.theme;
}

function applyLang() {
  document.documentElement.lang = app.lang;
  document.title = tr("app.title");

  document.querySelectorAll("[data-i18n]").forEach((node) => {
    node.textContent = tr(node.dataset.i18n);
  });
  document.querySelectorAll("[data-i18n-title]").forEach((node) => {
    const text = tr(node.dataset.i18nTitle);
    node.title = text;
    node.setAttribute("aria-label", text);
  });
  document.querySelectorAll("[data-i18n-aria]").forEach((node) => {
    node.setAttribute("aria-label", tr(node.dataset.i18nAria));
  });

  // 语言按钮显示「另一种语言」的缩写
  el.langLabel.textContent = app.lang === "zh-CN" ? "EN" : "中";
  for (const [node, key] of [
    [el.langToggle, "cap.lang"],
    [el.themeToggle, "cap.theme"],
  ]) {
    node.title = tr(key);
    node.setAttribute("aria-label", tr(key));
  }

  renderLicense();
  renderStatus();
  renderInstallHead();
  renderPathError();
  renderVersion();
  layoutPanel(app.step);
  syncBar();
  if (app.step === 1) scheduleLicenseGate();
}

/* ---------- 单面板形变 ---------- */

/** 每一步的面板宽度（像素），许可页最宽，欢迎页最窄 */
const VIEW_WIDTHS = [460, 760, 620, 520, 520];

/** 量出某个视图在指定宽度下的自然高度（视图平时是绝对定位，不占面板空间）
 *
 * 只临时改几何属性：visibility:hidden 的元素同样参与布局，量高度不需要把它藏起来。
 * 如果顺手把 opacity / visibility 也写成内联样式，offsetHeight 会强制样式重算，
 * 还原后浏览器会认为「活动视图从透明变成可见」，于是每次重新布局当前页都会闪一下。
 */
function measureView(view, width) {
  const saved = view.getAttribute("style");
  view.style.inset = "auto";
  view.style.left = "0";
  view.style.top = "0";
  view.style.width = `${width}px`;
  view.style.height = "auto";
  const height = view.offsetHeight;

  if (saved === null) view.removeAttribute("style");
  else view.setAttribute("style", saved);
  return height;
}

/** 按当前步骤调整面板尺寸，CSS 过渡负责「变大变小」的形变 */
function layoutPanel(index) {
  const stage = el.stage.getBoundingClientRect();
  const width = Math.max(320, Math.min(VIEW_WIDTHS[index], stage.width - 64));

  // 许可页撑满可用高度，让文档区自己滚动；其余页面按内容自然高度收缩，
  // 不用可用高度去截断，否则窗口较小时内容会被裁掉（此时由舞台区滚动兜底）。
  // 32 = 舞台上下内边距（22 + 10），减掉它面板才不会把舞台撑出滚动条
  const height = index === 1 ? Math.max(260, stage.height - 32) : measureView(el.views[index], width);

  el.panel.style.width = `${Math.round(width)}px`;
  el.panel.style.height = `${Math.round(height)}px`;
}

/** 面板尺寸过渡结束后再判定「是否滚到底」，否则量到的是过渡中的高度 */
function scheduleLicenseGate() {
  clearTimeout(gateTimer);
  gateTimer = setTimeout(checkLicenseGate, 380);
}

function showStep(index) {
  app.step = index;
  el.views.forEach((view, i) => view.classList.toggle("is-active", i === index));
  layoutPanel(index);
  syncBar();
  if (index === 1) scheduleLicenseGate();
  if (index === 2) refreshDisk();
}

function renderVersion() {
  el.sumVersion.textContent = app.version;
}

function syncBar() {
  const step = app.step;

  el.back.hidden = step === 0 || step === 4;
  el.back.disabled = app.busy;
  // 安装过程中不允许关闭，否则会留下半成品安装目录
  el.close.disabled = app.busy;

  el.next.textContent =
    step === 4 ? tr("btn.finish")
    : step === 3 ? tr(app.failed ? "btn.retry" : "btn.installing")
    : step === 2 ? tr("btn.start")
    : tr("btn.next");

  el.next.disabled =
    (step === 1 && !app.agreed) ||
    (step === 2 && validatePath(app.path) !== "") ||
    (step === 3 && !app.failed);
}

/* ---------- 许可协议 ---------- */

/** 中文界面默认显示译文（可切回原文）；英文界面始终显示原文 */
function licenseSource() {
  const original = typeof window.MOFUMOFU_LICENSE === "string" ? window.MOFUMOFU_LICENSE.trim() : "";
  const translated = typeof window.MOFUMOFU_LICENSE_ZH === "string" ? window.MOFUMOFU_LICENSE_ZH.trim() : "";
  const useTranslated = app.lang === "zh-CN" && translated !== "" && !app.licenseOriginal;
  return useTranslated ? translated : original;
}

function renderLicense() {
  const raw = licenseSource();
  const body = raw
    ? `<pre class="license-text">${escapeHtml(raw)}</pre>`
    : `<p>${escapeHtml(tr("license.missing"))}</p>`;
  el.license.innerHTML = body;

  // 重新渲染会重置滚动位置，门禁状态按 app 还原
  el.agree.disabled = !app.licenseRead;
  el.licenseHint.textContent = tr(app.licenseRead ? "license.hint.ok" : "license.hint.scroll");
  el.licenseHint.classList.toggle("is-ok", app.licenseRead);

  const canSwitch = app.lang === "zh-CN" && typeof window.MOFUMOFU_LICENSE_ZH === "string";
  el.licenseSwitch.hidden = !canSwitch;
  if (canSwitch) {
    el.licenseSwitch.textContent = tr(
      app.licenseOriginal ? "license.switch.toTranslated" : "license.switch.toOriginal"
    );
  }
}

function checkLicenseGate() {
  const box = el.license;
  // 面板隐藏时没有布局信息（scrollHeight / clientHeight 都是 0），
  // 此时判定会直接得出「已到底部」，等于绕过「必须滚动阅读」的门禁
  if (box.clientHeight === 0) return;

  const scrollable = box.scrollHeight - box.clientHeight > 4;
  const atBottom = !scrollable || box.scrollTop + box.clientHeight >= box.scrollHeight - 8;
  if (atBottom && !app.licenseRead) {
    app.licenseRead = true;
    el.agree.disabled = false;
    el.licenseHint.textContent = tr("license.hint.ok");
    el.licenseHint.classList.add("is-ok");
  }
}

/* ---------- 安装位置 ---------- */

/** 返回字典 key，空串表示合法 */
function validatePath(raw) {
  const value = raw.trim();
  if (!value) return "path.err.empty";
  if (!/^[A-Za-z]:[\\/]/.test(value)) return "path.err.absolute";
  if (/[<>:"|?*]/.test(value.slice(2))) return "path.err.illegal";
  if (/[. ]$/.test(value)) return "path.err.trailing";
  if (value.length > 200) return "path.err.long";
  return "";
}

function renderPathError() {
  const raw = el.pathInput.value;
  const error = validatePath(raw);
  const visible = error !== "" && raw.trim() !== "";
  el.pathInput.setAttribute("aria-invalid", visible ? "true" : "false");
  el.pathError.hidden = !visible;
  el.pathError.textContent = error ? tr(error) : "";
}

function setPath(value) {
  app.path = value;
  el.pathInput.value = value;
  renderPathError();
  syncBar();

  clearTimeout(diskTimer);
  diskTimer = setTimeout(refreshDisk, 260);
}

/** shadcn Progress：指示条用 transform 位移，同时同步 aria-valuenow */
function driveProgress(root, indicator, value) {
  const clamped = Math.max(0, Math.min(100, Math.round(value)));
  indicator.style.transform = `translateX(-${100 - clamped}%)`;
  root.setAttribute("aria-valuenow", String(clamped));
}

async function refreshDisk() {
  const target = app.path.trim();
  if (validatePath(target) !== "") {
    el.needSpace.textContent = "—";
    el.freeSpace.textContent = "—";
    driveProgress(el.spaceProgress, el.spaceFill, 0);
    el.spaceProgress.classList.remove("progress--destructive");
    return;
  }
  try {
    const info = await invoke("disk_info", { path: target });
    if (!info) return;
    const need = info.required_bytes || 0;
    const free = info.free_bytes || 0;
    el.needSpace.textContent = formatBytes(need);
    el.freeSpace.textContent = formatBytes(free);
    driveProgress(el.spaceProgress, el.spaceFill, free > 0 ? (need / free) * 100 : 100);
    el.spaceProgress.classList.toggle("progress--destructive", need > free);
  } catch (error) {
    /* 拿不到磁盘信息时不阻塞流程 */
  }
}

/* ---------- 安装进度 ---------- */

function resolveStatus(message) {
  if (!message) return { key: null, raw: "" };
  if (BACKEND_STATUS[message]) return { key: BACKEND_STATUS[message], raw: message };
  if (dict[FALLBACK_LANG][message] !== undefined) return { key: message, raw: message };
  return { key: null, raw: message };
}

function renderStatus() {
  const { key, raw } = app.status;
  const text = key ? tr(key) : raw;
  if (text) el.status.textContent = text;
}

function setProgress(percent, message) {
  const value = Math.max(0, Math.min(100, Math.round(percent)));
  el.percent.textContent = `${value}%`;
  driveProgress(el.installProgress, el.progressFill, value);
  app.status = resolveStatus(message);
  renderStatus();
}

function renderInstallHead() {
  el.installTitle.textContent = tr(app.failed ? "install.failedTitle" : "install.title");
  el.installLead.textContent = tr(app.failed ? "install.failedLead" : "install.lead");
}

function resetInstallView() {
  app.failed = false;
  el.progressBox.hidden = false;
  el.installError.hidden = true;
  renderInstallHead();
  layoutPanel(app.step);
}

function failInstall(message) {
  app.busy = false;
  app.failed = true;
  el.progressBox.hidden = true;
  el.errorMsg.textContent = message || tr("error.unknown");
  el.installError.hidden = false;
  renderInstallHead();
  layoutPanel(app.step);
  syncBar();
}

function handleFinished(report) {
  if (!report || !report.success) {
    failInstall(report && report.message);
    return;
  }
  app.busy = false;
  setProgress(100, "status.done");
  el.sumPath.textContent = app.path;
  // 安装成功但有非致命问题（卸载注册项被拦、快捷方式建不出来）时必须让用户看见
  el.doneWarning.textContent = (report && report.warning) || "";
  el.doneWarning.hidden = !(report && report.warning);
  setTimeout(() => showStep(4), 260);
}

async function startInstall() {
  if (app.busy) return;
  app.busy = true;
  showStep(3);
  resetInstallView();
  setProgress(0, "status.preparing");
  try {
    await invoke("start_install", { path: app.path.trim() });
  } catch (error) {
    failInstall(String(error));
  }
}

/* ---------- 事件绑定 ---------- */

function wire() {
  el.minimize.addEventListener("click", () => invoke("window_minimize"));
  el.close.addEventListener("click", () => invoke("window_close"));

  el.langToggle.addEventListener("click", () => {
    app.lang = app.lang === "zh-CN" ? "en-US" : "zh-CN";
    store.set(LANG_KEY, app.lang);
    applyLang();
  });

  el.themeToggle.addEventListener("click", () => {
    app.theme = app.theme === "dark" ? "light" : "dark";
    store.set(THEME_KEY, app.theme);
    applyTheme();
  });

  el.agree.addEventListener("change", (event) => {
    app.agreed = event.target.checked;
    syncBar();
  });

  el.license.addEventListener("scroll", checkLicenseGate);

  el.licenseSwitch.addEventListener("click", () => {
    app.licenseOriginal = !app.licenseOriginal;
    renderLicense();
    requestAnimationFrame(checkLicenseGate);
  });

  el.back.addEventListener("click", () => {
    if (app.busy) return;
    if (app.step === 3 && app.failed) {
      app.failed = false;
      showStep(2);
      return;
    }
    if (app.step > 0 && app.step < 3) showStep(app.step - 1);
  });

  el.next.addEventListener("click", async () => {
    if (el.next.disabled || app.busy) return;

    if (app.step === 4) {
      await invoke("finish_install", { path: app.path.trim(), launch: el.launch.checked });
      return;
    }

    if (app.step === 3) {
      if (app.failed) await startInstall();
      return;
    }

    if (app.step === 2) {
      await startInstall();
      return;
    }

    showStep(app.step + 1);
  });

  el.browse.addEventListener("click", async () => {
    const picked = await invoke("browse_folder");
    if (picked) setPath(picked);
  });

  el.pathInput.addEventListener("input", (event) => setPath(event.target.value));

  // 舞台尺寸变化时重新量一次面板。用 ResizeObserver 而不是 window resize：
  // 前者拿到的是稳定后的真实尺寸，窗口初始化阶段的瞬时值不会把面板算歪
  const relayout = () => {
    cancelAnimationFrame(layoutFrame);
    layoutFrame = requestAnimationFrame(() => {
      layoutPanel(app.step);
      if (app.step === 1) scheduleLicenseGate();
    });
  };

  if (typeof ResizeObserver === "function") {
    new ResizeObserver(relayout).observe(el.stage);
  } else {
    window.addEventListener("resize", relayout);
  }

  window.addEventListener("keydown", (event) => {
    if (event.key !== "Enter") return;
    const tag = event.target.tagName;
    if (tag === "INPUT" || tag === "BUTTON") return;
    el.next.click();
  });
}

/* ---------- 启动 ---------- */

async function boot() {
  collectElements();

  app.lang = pickLang();
  app.theme = pickTheme();
  applyTheme();
  applyLang();

  setProgress(0, "status.preparing");
  wire();
  showStep(app.step);

  // 首帧先按当前步骤定好尺寸，之后才打开形变过渡，避免开场「弹一下」
  requestAnimationFrame(() => requestAnimationFrame(() => el.panel.classList.add("is-ready")));

  await listen("install://progress", (event) => {
    const payload = event.payload || {};
    setProgress(payload.percent || 0, payload.message || "");
  });

  await listen("install://finished", (event) => handleFinished(event.payload || {}));

  try {
    const info = await invoke("app_info");
    if (info && info.version) {
      app.version = info.version;
      renderVersion();
      syncBar();
    }
    // 命令行给了 --dir 就用它预填安装目录
    if (info && info.install_dir) {
      app.path = info.install_dir;
      el.pathInput.value = info.install_dir;
      renderPathError();
    }
  } catch (error) {
    /* 忽略，沿用默认版本号 */
  }

  try {
    const preset = await invoke("default_install_path");
    if (preset) {
      app.path = preset;
      el.pathInput.value = preset;
      renderPathError();
    }
  } catch (error) {
    /* 忽略，沿用默认路径 */
  }

  checkLicenseGate();
  syncBar();
}

boot();
