//! 界面文案：中英双语，原样照搬旧前端的字典。

/// 界面语言
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum Lang {
    #[default]
    ZhCn,
    EnUs,
}

impl Lang {
    /// 另一种语言（语言按钮上显示的就是它的缩写）
    pub fn other(self) -> Lang {
        match self {
            Lang::ZhCn => Lang::EnUs,
            Lang::EnUs => Lang::ZhCn,
        }
    }

    /// 语言按钮上的缩写
    pub fn short(self) -> &'static str {
        match self {
            Lang::ZhCn => "中",
            Lang::EnUs => "EN",
        }
    }
}

static ZH: &[(&str, &str)] = &[
    ("app.title", "Mofumofu 安装器"),
    ("cap.lang", "切换语言"),
    ("cap.theme", "切换主题"),
    ("cap.minimize", "最小化"),
    ("cap.close", "关闭"),
    ("license.title", "许可协议"),
    ("license.agree", "我已阅读并同意许可协议"),
    ("license.hint.scroll", "请滚动阅读至底部"),
    ("license.hint.ok", "已阅读至底部"),
    ("license.switch.toOriginal", "查看英文原文"),
    ("license.switch.toTranslated", "查看中文译文"),
    ("license.missing", "未能读取许可文本"),
    ("path.title", "选择安装位置"),
    (
        "path.lead",
        "软件将安装到以下目录，你也可以点击浏览进行更改。",
    ),
    ("path.label", "安装目录"),
    ("path.browse", "浏览…"),
    ("path.need", "所需空间"),
    ("path.free", "可用空间"),
    ("path.spaceLabel", "磁盘占用"),
    ("path.err.empty", "请输入安装目录"),
    (
        "path.err.absolute",
        "请输入完整的绝对路径，例如 C:\\Program Files\\Mofumofu",
    ),
    ("path.err.illegal", "路径中包含非法字符"),
    ("path.err.trailing", "路径不能以空格或句点结尾"),
    ("path.err.long", "路径过长"),
    ("install.title", "正在安装"),
    ("install.lead", "请稍候，我们正在为你配置 Mofumofu…"),
    ("install.failedTitle", "安装失败"),
    (
        "install.failedLead",
        "安装过程中出现了问题，你可以重试或返回上一步修改安装目录。",
    ),
    ("install.progressLabel", "安装进度"),
    ("status.preparing", "正在准备…"),
    ("status.checkDir", "检查安装目录…"),
    ("status.copy", "复制程序文件…"),
    ("status.uninstaller", "写入卸载程序…"),
    ("status.elevated", "等待管理员授权…"),
    ("status.cleanup", "清理旧版本文件…"),
    ("status.register", "注册卸载信息…"),
    ("status.shortcut", "创建快捷方式…"),
    ("status.done", "安装完成"),
    ("status.demo", "演示模式：未找到 payload，未安装任何文件"),
    ("done.title", "安装完成"),
    ("done.lead", "Mofumofu 已经准备就绪，现在就可以开始使用了。"),
    ("done.path", "安装位置"),
    ("done.version", "版本"),
    ("done.launch", "安装完成后立即启动 Mofumofu"),
    ("done.pack", "整合包"),
    ("done.updateLink", "检查整合包更新"),
    ("pack.pathLabel", "整合包安装位置"),
    ("pack.packageLabel", "整合包文件"),
    ("pack.browsePackage", "选择…"),
    ("pack.download", "从 GitHub 下载"),
    ("pack.shortcut", "创建桌面快捷方式"),
    ("pack.portable", "便携模式"),
    ("pack.launch", "安装完成后启动启动器"),
    ("pack.embedded", "使用安装器内嵌的整合包"),
    (
        "pack.external",
        "未找到内嵌整合包，请选择一个 .zip 整合包或从 GitHub 下载",
    ),
    ("pack.downloading", "正在从 GitHub 下载整合包…"),
    ("pack.downloadOk", "整合包已下载"),
    ("pack.downloadFail", "整合包下载失败"),
    ("pack.softwareLabel", "软件安装位置"),
    (
        "pack.installed",
        "已检测到本机已安装 Mofumofu，本次只安装整合包。",
    ),
    (
        "pack.notInstalled",
        "本机尚未安装 Mofumofu，将先安装启动器，再安装整合包。",
    ),
    ("pack.needPackage", "请先选择整合包文件"),
    (
        "pack.simpleHint",
        "作者为这个整合包启用了简单模式：按推荐设置安装，装完直接启动。",
    ),
    ("step.check", "检查安装包"),
    ("step.verify", "校验安装包"),
    ("step.extract", "释放启动器"),
    ("step.config", "写入配置"),
    ("step.minecraft", "释放游戏文件"),
    ("step.finish", "完成"),
    ("btn.cancel", "取消"),
    ("btn.back", "上一步"),
    ("btn.next", "下一步"),
    ("btn.start", "开始安装"),
    ("btn.installing", "安装中…"),
    ("btn.retry", "重试"),
    ("btn.finish", "完成"),
    ("error.unknown", "未知错误"),
];

static EN: &[(&str, &str)] = &[
    ("app.title", "Mofumofu Installer"),
    ("cap.lang", "Switch language"),
    ("cap.theme", "Switch theme"),
    ("cap.minimize", "Minimize"),
    ("cap.close", "Close"),
    ("license.title", "License Agreement"),
    ("license.agree", "I have read and agree to the license agreement"),
    ("license.hint.scroll", "Scroll to the bottom to continue"),
    ("license.hint.ok", "Read to the end"),
    ("license.switch.toOriginal", "View English original"),
    ("license.switch.toTranslated", "View Chinese translation"),
    ("license.missing", "License text unavailable"),
    ("path.title", "Choose install location"),
    ("path.lead", "Mofumofu will be installed to the folder below. Use Browse to change it."),
    ("path.label", "Install folder"),
    ("path.browse", "Browse…"),
    ("path.need", "Required"),
    ("path.free", "Available"),
    ("path.spaceLabel", "Disk usage"),
    ("path.err.empty", "Please enter an install folder"),
    ("path.err.absolute", "Enter a full absolute path, for example C:\\Program Files\\Mofumofu"),
    ("path.err.illegal", "The path contains invalid characters"),
    ("path.err.trailing", "The path cannot end with a space or a period"),
    ("path.err.long", "The path is too long"),
    ("install.title", "Installing"),
    ("install.lead", "One moment while we set up Mofumofu for you…"),
    ("install.failedTitle", "Installation failed"),
    ("install.failedLead", "Something went wrong. You can retry, or go back and change the install folder."),
    ("install.progressLabel", "Installation progress"),
    ("status.preparing", "Preparing…"),
    ("status.checkDir", "Checking install folder…"),
    ("status.copy", "Copying files…"),
    ("status.uninstaller", "Writing uninstaller…"),
    ("status.elevated", "Waiting for administrator approval…"),
    ("status.cleanup", "Removing old files…"),
    ("status.register", "Registering uninstall entry…"),
    ("status.shortcut", "Creating shortcuts…"),
    ("status.done", "Installation complete"),
    ("status.demo", "Demo mode: no payload found, nothing installed"),
    ("done.title", "Installation complete"),
    ("done.lead", "Mofumofu is ready, you can start using it now."),
    ("done.path", "Install location"),
    ("done.version", "Version"),
    ("done.launch", "Launch Mofumofu right after installation"),
    ("done.pack", "Modpack"),
    ("done.updateLink", "Check for modpack updates"),
    ("pack.pathLabel", "Modpack location"),
    ("pack.packageLabel", "Modpack file"),
    ("pack.browsePackage", "Choose…"),
    ("pack.download", "Download from GitHub"),
    ("pack.shortcut", "Create a desktop shortcut"),
    ("pack.portable", "Portable mode"),
    ("pack.launch", "Launch the launcher after installation"),
    ("pack.embedded", "Using the modpack embedded in the installer"),
    ("pack.external", "No embedded modpack found. Choose a .zip modpack or download it from GitHub."),
    ("pack.downloading", "Downloading the modpack from GitHub…"),
    ("pack.downloadOk", "Modpack downloaded"),
    ("pack.downloadFail", "Failed to download the modpack"),
    ("pack.softwareLabel", "Software location"),
    ("pack.installed", "Mofumofu is already installed. Only the modpack will be installed."),
    ("pack.notInstalled", "Mofumofu is not installed yet. The launcher is installed first, then the modpack."),
    ("pack.needPackage", "Choose a modpack file first"),
    ("pack.simpleHint", "The author enabled simple mode for this modpack: install with the recommended settings and launch right away."),
    ("step.check", "Checking package"),
    ("step.verify", "Verifying package"),
    ("step.extract", "Extracting launcher"),
    ("step.config", "Writing config"),
    ("step.minecraft", "Extracting game files"),
    ("step.finish", "Finishing"),
    ("btn.cancel", "Cancel"),
    ("btn.back", "Back"),
    ("btn.next", "Next"),
    ("btn.start", "Install"),
    ("btn.installing", "Installing…"),
    ("btn.retry", "Retry"),
    ("btn.finish", "Finish"),
    ("error.unknown", "Unknown error"),
];

fn lookup(table: &'static [(&'static str, &'static str)], key: &str) -> Option<&'static str> {
    table
        .iter()
        .find(|(name, _)| *name == key)
        .map(|(_, text)| *text)
}

/// 取文案；当前语言没有就回退到中文，再没有就原样返回 key
pub fn tr(lang: Lang, key: &str) -> String {
    let table = match lang {
        Lang::ZhCn => ZH,
        Lang::EnUs => EN,
    };
    lookup(table, key)
        .or_else(|| lookup(ZH, key))
        .unwrap_or(key)
        .to_string()
}

/// 后端偶尔直接给字典 key：认得就返回这个 key（'static），否则 None
pub fn key_if_known(key: &str) -> Option<&'static str> {
    ZH.iter()
        .find(|(name, _)| *name == key)
        .map(|(name, _)| *name)
}
