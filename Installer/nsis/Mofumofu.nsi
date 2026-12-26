; =============================================================================
; Mofumofu 安装内核（NSIS）
;
; 只做「释放文件 + 写卸载注册项 + 建快捷方式 + 生成卸载器」，永远不显示界面。
; 界面在 Installer/src-shell 的 CPUI（Rust）壳里：壳把本 exe 释放到临时目录后静默运行它。
;
; 参数一律走环境变量（不用命令行）：NSIS 的 /D= 必须是最后一个参数且不能带引号，
; 安装目录带空格时自己拼命令行极易踩坑。
;
;   MOFUMOFU_INSTDIR    安装目录（绝对路径）；不给就用默认路径
;   MOFUMOFU_SCOPE      user | machine   写 HKCU/个人快捷方式 还是 HKLM/公共快捷方式
;   MOFUMOFU_FILES      1 | 0            是否释放程序文件（默认 1）
;   MOFUMOFU_INTEGRATE  1 | 0            是否写注册项与快捷方式（默认 1）
;   MOFUMOFU_SHORTCUTS  1 | 0            是否创建桌面与开始菜单快捷方式（默认 1）
;   MOFUMOFU_STATUS     进度文件路径；内核往里写 0-100 的整数，壳轮询它显示进度
;
; 退出码（壳据此判断结果）：
;   0  全部成功
;   2  文件写入失败（安装不完整）
;   3  文件已装好，但注册项 / 快捷方式写入失败（壳按「成功但有警告」处理）
;
; gen/ 下的四个文件由 Installer/scripts/gen_nsis_files.py 在构建期生成：
;   payload.nsh          载荷体积（写进卸载项的 EstimatedSize）
;   install_files.nsh    逐文件 File 指令（不用通配符，避免漏掉无扩展名文件）
;   uninstall_files.nsh  逐文件 Delete + 逐目录 RMDir（只删自己装的，保留用户数据）
;   manifest.json        安装标记 mofumofu.install.json 的内容
; =============================================================================

Unicode true
; 不用 /SOLID：solid 压缩要把整个数据块解压进内存，158 MB 载荷下开销很大
SetCompressor lzma

!ifndef VERSION
  !define VERSION "Mofu_Snapshot"
!endif
!ifndef OUT_FILE
  !define OUT_FILE "Mofumofu-Kernel.exe"
!endif
!ifndef GEN_DIR
  !define GEN_DIR "gen"
!endif

!define APPNAME     "Mofumofu"
!define PUBLISHER   "Mofumofu Project"
!define EXENAME     "Mofumofu.Launcher.exe"
!define MARKER      "mofumofu.install.json"
!define UNINSTALLER "Uninstall.exe"
!define UNINSTKEY   "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"

Name "${APPNAME} ${VERSION}"
OutFile "${OUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\${APPNAME}"

; 提权由壳负责（壳先判断目标目录写不写得进去，再决定要不要 runas 重跑）。
; 内核自己绝不申请管理员权限：声明成 admin 会让用户级静默升级也弹 UAC。
RequestExecutionLevel user

; 没有任何 Page：本内核永远无界面
ShowInstDetails nevershow
ShowUninstDetails nevershow

!include LogicLib.nsh
!include "path_helpers.nsh"
!include "${GEN_DIR}\payload.nsh"

Var InstDirEnv
Var Scope
Var Files
Var Integrate
Var Shortcuts
Var StatusFile

Function .onInit
  ; 即使有人直接双击内核也不弹窗（normal 是「取消静默」，别写反）
  SetSilent silent

  ReadEnvStr $InstDirEnv "MOFUMOFU_INSTDIR"
  ${If} $InstDirEnv != ""
    StrCpy $InstDir $InstDirEnv
  ${EndIf}

  ReadEnvStr $Scope "MOFUMOFU_SCOPE"
  ${If} $Scope == ""
    StrCpy $Scope "user"
  ${EndIf}

  ReadEnvStr $Files "MOFUMOFU_FILES"
  ${If} $Files == ""
    StrCpy $Files "1"
  ${EndIf}

  ReadEnvStr $Integrate "MOFUMOFU_INTEGRATE"
  ${If} $Integrate == ""
    StrCpy $Integrate "1"
  ${EndIf}

  ReadEnvStr $Shortcuts "MOFUMOFU_SHORTCUTS"
  ${If} $Shortcuts == ""
    StrCpy $Shortcuts "1"
  ${EndIf}

  ReadEnvStr $StatusFile "MOFUMOFU_STATUS"

  ; 启动探针：壳靠它区分「内核没起来」和「内核起来了但装文件失败」
  ${If} $StatusFile != ""
    FileOpen $9 "$StatusFile" w
    FileWrite $9 "0"
    FileClose $9
    ClearErrors
  ${EndIf}
FunctionEnd

Section "Mofumofu" SecMain
  ${If} $Files == "1"
    SetOutPath $InstDir
    ClearErrors

    ; 逐文件安装；每组文件之后检查错误并写一次进度
    !include "${GEN_DIR}\install_files.nsh"

    Goto files_ok
    files_failed:
      SetErrorLevel 2
      Quit
    files_ok:

    ; 安装标记必须落在安装目录根：启动器只判断它存不存在（GitHubUpdater.IsInstalled）
    SetOutPath $InstDir
    File /oname=${MARKER} "${GEN_DIR}\manifest.json"

    WriteUninstaller "$InstDir\${UNINSTALLER}"
  ${EndIf}

  ${If} $Integrate == "1"
    ClearErrors

    ${If} $Scope == "machine"
      SetShellVarContext all
      SetRegView 64
      WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${APPNAME}"
      WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
      WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "${PUBLISHER}"
      WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$InstDir"
      WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$InstDir\${EXENAME}"
      WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" '"$InstDir\${UNINSTALLER}"'
      WriteRegStr HKLM "${UNINSTKEY}" "QuietUninstallString" '"$InstDir\${UNINSTALLER}" /S'
      WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
      WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
      WriteRegDWORD HKLM "${UNINSTKEY}" "EstimatedSize" ${PAYLOAD_SIZE_KB}
    ${Else}
      SetShellVarContext current
      SetRegView 64
      WriteRegStr HKCU "${UNINSTKEY}" "DisplayName" "${APPNAME}"
      WriteRegStr HKCU "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
      WriteRegStr HKCU "${UNINSTKEY}" "Publisher" "${PUBLISHER}"
      WriteRegStr HKCU "${UNINSTKEY}" "InstallLocation" "$InstDir"
      WriteRegStr HKCU "${UNINSTKEY}" "DisplayIcon" "$InstDir\${EXENAME}"
      WriteRegStr HKCU "${UNINSTKEY}" "UninstallString" '"$InstDir\${UNINSTALLER}"'
      WriteRegStr HKCU "${UNINSTKEY}" "QuietUninstallString" '"$InstDir\${UNINSTALLER}" /S'
      WriteRegDWORD HKCU "${UNINSTKEY}" "NoModify" 1
      WriteRegDWORD HKCU "${UNINSTKEY}" "NoRepair" 1
      WriteRegDWORD HKCU "${UNINSTKEY}" "EstimatedSize" ${PAYLOAD_SIZE_KB}
    ${EndIf}

    ${If} $Shortcuts == "1"
      ; 目标就在安装目录里，Windows 会用目标所在目录作为「起始位置」
      SetOutPath $InstDir
      CreateShortCut "$DESKTOP\${APPNAME}.lnk" "$InstDir\${EXENAME}" "" "$InstDir\${EXENAME}" 0 SW_SHOWNORMAL "" "${APPNAME}"
      CreateShortCut "$SMPROGRAMS\${APPNAME}.lnk" "$InstDir\${EXENAME}" "" "$InstDir\${EXENAME}" 0 SW_SHOWNORMAL "" "${APPNAME}"
    ${EndIf}

    ; 文件已经装好了，这里失败只算警告：壳会提示「应用和功能里可能看不到」
    IfErrors 0 integrate_ok
      SetErrorLevel 3
      Quit
    integrate_ok:
  ${EndIf}
SectionEnd

; -----------------------------------------------------------------------------
; 卸载
; -----------------------------------------------------------------------------

Function un.onInit
  ; 机器级安装写的是 HKLM 与公共快捷方式，必须管理员权限才删得掉。
  ; 没提权就把自己 runas 重跑一遍，成功后本进程直接退出。
  ;
  ; 判断「本安装是不是机器级」必须比对 InstallLocation：只看 HKLM 里有没有 Mofumofu
  ; 的卸载项是不够的——机器上可能残留着另一次安装（或测试）留下的记录，
  ; 那会让用户级卸载也去弹 UAC，用户点「否」就什么都删不掉。
  SetRegView 64
  ReadRegStr $0 HKLM "${UNINSTKEY}" "InstallLocation"
  ${If} $0 != ""
    ; 归一化后比较（尾随反斜杠、正斜杠、..、大小写都不影响），否则带尾随 \ 的
    ; 机器级安装会认不出自己，不弹 UAC 也删不掉 HKLM 与 Program Files 里的文件
    !insertmacro MOFU_SAME_DIR $0 $InstDir
    ${If} $R9 == 1
      System::Call 'shell32::IsUserAnAdmin() i .r2'
      ${If} $2 == 0
        System::Call 'Shell32::ShellExecuteW(i 0, w "runas", w "$InstDir\${UNINSTALLER}", w "/S", w 0, i 1) i .r3'
        Quit
      ${EndIf}
    ${EndIf}
  ${EndIf}
FunctionEnd

Section "Uninstall"
  ; 只删自己装进去的文件：安装目录里可能有 .minecraft（启动器的默认游戏目录）等用户数据
  !include "${GEN_DIR}\uninstall_files.nsh"

  Delete "$InstDir\${MARKER}"
  Delete "$InstDir\${UNINSTALLER}"

  ; 快捷方式与卸载注册项：两种作用域都清一遍，安装时写的是哪个都能删干净
  SetShellVarContext current
  Delete "$DESKTOP\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}.lnk"
  SetShellVarContext all
  Delete "$DESKTOP\${APPNAME}.lnk"
  Delete "$SMPROGRAMS\${APPNAME}.lnk"

  ; 只删指向本安装目录的那条记录，别把机器上另一次安装的卸载项一起清掉。
  ; InstallLocation 先归一化再比较：安装时用户给的路径可能带尾随 \、/ 或 ..
  SetRegView 64
  ReadRegStr $0 HKCU "${UNINSTKEY}" "InstallLocation"
  ${If} $0 != ""
    !insertmacro MOFU_SAME_DIR $0 $InstDir
    ${If} $R9 == 1
      DeleteRegKey HKCU "${UNINSTKEY}"
    ${EndIf}
  ${EndIf}
  ReadRegStr $0 HKLM "${UNINSTKEY}" "InstallLocation"
  ${If} $0 != ""
    !insertmacro MOFU_SAME_DIR $0 $InstDir
    ${If} $R9 == 1
      DeleteRegKey HKLM "${UNINSTKEY}"
    ${EndIf}
  ${EndIf}

  ; 非递归：目录里还有用户数据就留着
  RMDir "$InstDir"
SectionEnd
