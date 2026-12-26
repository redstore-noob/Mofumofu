; =============================================================================
; 路径比较辅助（NSIS 安装 / 卸载共用）
;
; 卸载器靠 InstallLocation 是否等于 $InstDir 来决定「这条卸载项是不是本安装写的」。
; 直接 lstrcmpi 不够：用户给的安装目录可能带尾随反斜杠、正斜杠或 ..，
; 而卸载器里的 $InstDir 是系统按真实目录给出的规范形式，比不相等就会漏删注册项、
; 漏提权（机器级安装留在 Program Files 里删不掉）。
;
; 这里统一用 GetFullPathNameW 归一化（解析 ..、把 / 换成 \），再去掉尾随分隔符，
; 最后用 NSIS 的 == 比较（不区分大小写）。保留盘符根（C:\）的分隔符。
; =============================================================================

!macro MOFU_TRIM_DIR VAR
  ${Do}
    StrCpy $R4 ${VAR} 1 -1
    ${If} $R4 != "\"
    ${AndIf} $R4 != "/"
      ${ExitDo}
    ${EndIf}
    ; 只剩盘符根（如 C:\）时不能再删，否则会变成驱动器相对路径 C:
    StrCpy $R5 ${VAR} 4
    ${If} $R5 == ${VAR}
      StrCpy $R5 ${VAR} 1 1
      ${If} $R5 == ":"
        ${ExitDo}
      ${EndIf}
    ${EndIf}
    StrCpy ${VAR} ${VAR} -1
  ${Loop}
!macroend

; 比较两个目录是否指向同一位置，结果写入 $R9（1 相同，0 不同）。
; 会改写 $R0-$R5、$R9，调用方不要在这些寄存器里放还需要用的值。
!macro MOFU_SAME_DIR A B
  System::Call 'kernel32::GetFullPathNameW(t "${A}", i 1024, w .R0, p 0) i .R1'
  System::Call 'kernel32::GetFullPathNameW(t "${B}", i 1024, w .R2, p 0) i .R3'
  ${If} $R1 == 0
    StrCpy $R0 "${A}"
  ${EndIf}
  ${If} $R3 == 0
    StrCpy $R2 "${B}"
  ${EndIf}
  !insertmacro MOFU_TRIM_DIR $R0
  !insertmacro MOFU_TRIM_DIR $R2
  StrCpy $R9 0
  ${If} $R0 == $R2
    StrCpy $R9 1
  ${EndIf}
!macroend
