<#
.SYNOPSIS
    本地一键产出 Mofumofu 单文件安装器（步骤与 .github/workflows/release.yml 的 Windows job 一致）。

.DESCRIPTION
    1. dotnet publish 启动器（自包含单文件）到 publish/win-x64，作为 payload
    2. cargo build --release 构建安装器外壳（CPUI，纯 CPU 渲染，不依赖 WebView2）
    3. gen_nsis_files.py 生成 NSIS 内核需要的文件清单与安装标记
    4. makensis 编译 NSIS 内核（只负责装文件 / 卸载注册项 / 快捷方式 / 卸载器）
    5. pack_kernel.py 把内核追加到外壳 exe 尾部，得到 dist/Mofumofu-Setup-win-x64.exe

.PARAMETER Version
    覆盖版本号（例如 v2.5.0 或 v2.5.0-preview.1）；留空则按 MOFUMOFU_VERSION → CI 的 MOFU_BUILD_TAG → Mofu_Snapshot 依次取。

.PARAMETER SkipPublish
    跳过 dotnet publish（publish/win-x64 已经有产物时用）。
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$installerDir = Join-Path $repo 'Installer'
$shellDir = Join-Path $installerDir 'src-shell'
$payloadDir = Join-Path $repo 'publish/win-x64'
$nsisDir = Join-Path $installerDir 'nsis'
$kernelExe = Join-Path $nsisDir 'Mofumofu-Kernel.exe'
$shellExe = Join-Path $shellDir 'target/release/mofumofu-installer.exe'
$outFile = Join-Path $repo 'dist/Mofumofu-Setup-win-x64.exe'

function Invoke-Step {
    param([string]$Name, [scriptblock]$Action)
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "$Name 失败（退出码 $LASTEXITCODE）"
    }
}

function Resolve-Makensis {
    $command = Get-Command makensis -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }
    foreach ($candidate in @('C:\Program Files (x86)\NSIS\makensis.exe', 'C:\Program Files\NSIS\makensis.exe')) {
        if (Test-Path $candidate) { return $candidate }
    }
    throw '找不到 makensis：请先安装 NSIS（winget install NSIS.NSIS）'
}

# 版本号：命令行 > 环境变量 MOFUMOFU_VERSION > CI 的 MOFU_BUILD_TAG > Mofu_Snapshot。
# 与启动器的 Directory.Build.props、src-shell/build.rs 是同一套规则；
# 壳界面、NSIS 内核的卸载注册项与安装标记都用这一个版本号。
if (-not $Version) { $Version = $env:MOFUMOFU_VERSION }
if (-not $Version -and $env:GITHUB_ACTIONS -eq 'true' -and $env:MOFU_BUILD_TAG) { $Version = $env:MOFU_BUILD_TAG }
if (-not $Version) { $Version = 'Mofu_Snapshot' }
# 交给 build.rs 注入外壳
$env:MOFUMOFU_VERSION = $Version
Write-Host "安装器版本：$Version"

# 1) payload：与安装器、便携版共用同一份发布产物
if (-not $SkipPublish) {
    # dotnet publish 不会清掉输出目录里上一版的旧文件；残留的旧程序集会被一起打进
    # 安装载荷并写进 manifest，新版本会带着上一版的废弃文件
    if (Test-Path $payloadDir) {
        Remove-Item -Recurse -Force $payloadDir
    }
    Invoke-Step '发布启动器 payload' {
        dotnet publish (Join-Path $repo 'Mofumofu.Launcher/Mofumofu.Launcher.csproj') -c Release -r win-x64 `
            -p:PublishSingleFile=true `
            -p:SelfContained=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=true `
            -p:DebugType=embedded `
            -p:PublishTrimmed=false `
            -o $payloadDir
    }
}

if (-not (Test-Path (Join-Path $payloadDir 'Mofumofu.Launcher.exe'))) {
    throw "payload 缺少 Mofumofu.Launcher.exe：$payloadDir"
}

# 外壳把图标编译进 exe（include_bytes!），缺了直接编不过
if (-not (Test-Path (Join-Path $installerDir 'dist/assets/appicon.png'))) {
    throw '缺少 Installer/dist/assets/appicon.png（外壳的窗口图标）'
}

# 2) 安装器外壳：CPUI（Rust）。许可文本用 include_str! 直接嵌进 exe，不需要再同步；
#    版本号由 build.rs 从 MOFUMOFU_VERSION 注入，不再改源码
Invoke-Step '构建 CPUI 安装器外壳' {
    cargo build --release --manifest-path (Join-Path $shellDir 'Cargo.toml')
}

if (-not (Test-Path $shellExe)) {
    throw "外壳没有构建出来：$shellExe"
}

# 3) NSIS 内核的构建期文件：逐文件安装清单、卸载清单、安装标记
Invoke-Step '生成 NSIS 构建文件' {
    python (Join-Path $installerDir 'scripts/gen_nsis_files.py') --payload $payloadDir --version $Version
}

# 4) 编译 NSIS 内核
$makensis = Resolve-Makensis
Invoke-Step '编译 NSIS 内核' {
    & $makensis /INPUTCHARSET UTF8 "/DVERSION=$Version" "/DOUT_FILE=$kernelExe" (Join-Path $nsisDir 'Mofumofu.nsi')
}

# 5) 单文件安装器：外壳 + 尾随的 NSIS 内核
Invoke-Step '追加内核生成单文件安装器' {
    $installedSize = (Get-ChildItem $payloadDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
    python (Join-Path $installerDir 'scripts/pack_kernel.py') `
        --exe $shellExe `
        --kernel $kernelExe `
        --installed-size $installedSize `
        --out $outFile
}

$size = [math]::Round((Get-Item $outFile).Length / 1MB, 1)
Write-Host ""
Write-Host "完成：$outFile（$size MB）" -ForegroundColor Green
Write-Host ('试装：  {0} --silent --dir "{1}\Mofumofu-test" --no-shortcuts' -f $outFile, $env:TEMP)
Write-Host "卸载：  <安装目录>\Uninstall.exe"
