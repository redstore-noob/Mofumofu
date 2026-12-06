<#
.SYNOPSIS
    本地一键产出 Mofumofu 单文件安装器（步骤与 .github/workflows/release.yml 的 Windows job 一致）。

.DESCRIPTION
    1. dotnet publish 启动器（自包含单文件）到 publish/win-x64，作为 payload
    2. 同步许可文本到 Installer/dist/license.js
    3. tauri build --no-bundle 产出安装器本体
    4. pack_payload.py 把 payload 追加到安装器 exe 尾部，得到 dist/Mofumofu-Setup-win-x64.exe

.PARAMETER Version
    覆盖版本号（合法 semver，例如 2.5.0 或 2.5.0-preview.1）；留空则沿用仓库内版本。

.PARAMETER SkipPublish
    跳过 dotnet publish（publish/win-x64 已经有产物时用）。

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File Installer/scripts/build_installer.ps1
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$installerDir = Join-Path $repo 'Installer'
$payloadDir = Join-Path $repo 'publish/win-x64'
$outFile = Join-Path $repo 'dist/Mofumofu-Setup-win-x64.exe'

function Invoke-Step {
    param([string]$Name, [scriptblock]$Action)
    Write-Host "==> $Name" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "$Name 失败（退出码 $LASTEXITCODE）"
    }
}

# 1) payload：与安装器、便携版共用同一份发布产物
if (-not $SkipPublish) {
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

# 2) 许可文本：安装器「许可协议」页直接读 dist/license.js
Invoke-Step '同步许可文本' {
    python (Join-Path $installerDir 'scripts/sync_license.py')
}

# 3) 前端依赖：dist/ 是零构建前端，只有 tauri CLI 需要 npm 包
if (-not (Test-Path (Join-Path $installerDir 'node_modules'))) {
    Invoke-Step '安装前端依赖' {
        Push-Location $installerDir
        try { npm ci } finally { Pop-Location }
    }
}

# 4) 安装器本体：--no-bundle 只要 Tauri exe，payload 由下一步追加
Invoke-Step '构建 Tauri 安装器' {
    Push-Location $installerDir
    try {
        $tauriArgs = @('build', '--no-bundle', '--ci')

        if ($Version) {
            # 版本号两处同步：installer.rs 决定界面与注册表，tauri.conf.json 决定包元数据
            $rs = Join-Path $installerDir 'src-tauri/src/installer.rs'
            $text = Get-Content -Raw -Encoding UTF8 $rs
            $text = (New-Object System.Text.RegularExpressions.Regex 'version:s*"[^"]*"').Replace($text, "version: `"$Version`"", 1)
            [System.IO.File]::WriteAllText($rs, $text, (New-Object System.Text.UTF8Encoding $false))

            $configFile = Join-Path $installerDir 'tauri.version.json'
            [System.IO.File]::WriteAllText($configFile, "{ `"version`": `"$Version`" }", (New-Object System.Text.UTF8Encoding $false))
            $tauriArgs += @('--config', 'tauri.version.json')
        }

        # 优先用本地已安装的 CLI：npx 在部分环境会被 pnpm 接管（ERR_PNPM_DLX_NO_BIN）
        $tauriCli = Join-Path $installerDir 'node_modules/.bin/tauri.cmd'
        if (Test-Path $tauriCli) {
            & $tauriCli @tauriArgs
        }
        else {
            npx tauri @tauriArgs
        }
    }
    finally {
        Pop-Location
    }
}

# 5) 单文件安装器
Invoke-Step '追加 payload 生成单文件安装器' {
    python (Join-Path $installerDir 'scripts/pack_payload.py') `
        --exe (Join-Path $installerDir 'src-tauri/target/release/mofumofu-installer.exe') `
        --payload $payloadDir `
        --out $outFile
}

$size = [math]::Round((Get-Item $outFile).Length / 1MB, 1)
Write-Host ""
Write-Host "完成：$outFile（$size MB）" -ForegroundColor Green
Write-Host ('试装：  {0} --silent --dir "{1}\Mofumofu-test" --no-shortcuts' -f $outFile, $env:TEMP)
Write-Host "卸载：  <安装目录>\uninstall.exe"
