; TYChat 安装器脚本
; 编码：UTF-8 with BOM（含中文，缺 BOM 会被按 ANSI 解析导致乱码）
;
; 设计要点：
;   - 装到 %LOCALAPPDATA%\Programs\TYChat，RequestExecutionLevel user → 普通用户免 UAC
;   - 注册表只写 HKCU，不碰 HKLM
;   - 卸载时保留 %APPDATA%\TYChat（用户消息与配置），只删程序

Unicode true

!define PRODUCT_NAME      "TYChat"
!define PRODUCT_VERSION   "0.1.0"
!define PRODUCT_PUBLISHER "TYChat"
!define UNINST_KEY        "Software\Microsoft\Windows\CurrentVersion\Uninstall\TYChat"

Name "${PRODUCT_NAME} ${PRODUCT_VERSION}"
OutFile "..\dist\TYChat-Setup-${PRODUCT_VERSION}.exe"
InstallDir "$LOCALAPPDATA\Programs\TYChat"
InstallDirRegKey HKCU "${UNINST_KEY}" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
ShowInstDetails show
ShowUninstDetails show

!include "MUI2.nsh"

!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\tychat.exe"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 TYChat"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"

; ---------------------------------------------------------------------------
Section "TYChat 主程序（必需）" SecMain
    SectionIn RO

    SetOutPath "$INSTDIR"
    File /r "..\dist\TYChat\*.*"

    ; 开始菜单
    CreateDirectory "$SMPROGRAMS\TYChat"
    CreateShortCut "$SMPROGRAMS\TYChat\TYChat.lnk" "$INSTDIR\tychat.exe"
    CreateShortCut "$SMPROGRAMS\TYChat\启动服务端.lnk" "$INSTDIR\TYChat-backend.exe"
    CreateShortCut "$SMPROGRAMS\TYChat\卸载 TYChat.lnk" "$INSTDIR\Uninstall.exe"

    ; 桌面
    CreateShortCut "$DESKTOP\TYChat.lnk" "$INSTDIR\tychat.exe"

    WriteUninstaller "$INSTDIR\Uninstall.exe"

    ; 控制面板"应用和功能"条目（HKCU，免管理员）
    WriteRegStr   HKCU "${UNINST_KEY}" "DisplayName"     "${PRODUCT_NAME}"
    WriteRegStr   HKCU "${UNINST_KEY}" "DisplayVersion"  "${PRODUCT_VERSION}"
    WriteRegStr   HKCU "${UNINST_KEY}" "Publisher"       "${PRODUCT_PUBLISHER}"
    WriteRegStr   HKCU "${UNINST_KEY}" "InstallDir"      "$INSTDIR"
    WriteRegStr   HKCU "${UNINST_KEY}" "DisplayIcon"     "$INSTDIR\tychat.exe"
    WriteRegStr   HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegStr   HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
    WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1

    WriteRegStr HKCU "Software\TYChat" "InstallDir" "$INSTDIR"
SectionEnd

; ---------------------------------------------------------------------------
Section "Uninstall"
    Delete "$SMPROGRAMS\TYChat\*.lnk"
    RMDir  "$SMPROGRAMS\TYChat"
    Delete "$DESKTOP\TYChat.lnk"

    DeleteRegKey HKCU "${UNINST_KEY}"
    DeleteRegKey HKCU "Software\TYChat"

    Delete "$INSTDIR\Uninstall.exe"
    RMDir /r "$INSTDIR"

    ; 注意：%APPDATA%\TYChat 存放消息数据库与登录配置，卸载时故意保留。
    ; 若需要彻底清除，用户可手动删除该目录。
SectionEnd
