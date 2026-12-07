Unicode true
ManifestDPIAware true
RequestExecutionLevel user
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"

!ifndef APP_VERSION
  !define APP_VERSION "0.2.0-dev.10"
!endif
!ifndef FILE_VERSION
  !define FILE_VERSION "0.2.0.10"
!endif
!ifndef PAYLOAD_DIR
  !error "PAYLOAD_DIR is required"
!endif
!ifndef OUTPUT_FILE
  !error "OUTPUT_FILE is required"
!endif
!if /FileExists "${PAYLOAD_DIR}\Runvoke.Setup.exe"
!else
  !error "Payload is missing Runvoke.Setup.exe"
!endif
!if /FileExists "${PAYLOAD_DIR}\install-files.json"
!else
  !error "Payload is missing install-files.json"
!endif
!ifndef PRODUCT_KEY
  !define PRODUCT_KEY "Software\Runvoke\Native"
!endif
!ifndef UNINSTALL_KEY
  !define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Runvoke.Native"
!endif

Name "Runvoke"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\Runvoke"
InstallDirRegKey HKCU "${PRODUCT_KEY}" "InstallDir"
BrandingText "Runvoke"
VIProductVersion "${FILE_VERSION}"
VIAddVersionKey /LANG=2052 "ProductName" "Runvoke"
VIAddVersionKey /LANG=2052 "FileDescription" "Runvoke 安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=2052 "LegalCopyright" "Runvoke contributors"

!define MUI_ICON "..\Runvoke.WinUI\Assets\Runvoke.ico"
!define MUI_UNICON "..\Runvoke.WinUI\Assets\Runvoke.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\Runvoke.WinUI.exe"
!define MUI_FINISHPAGE_RUN_TEXT "启动 Runvoke"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Var WaitPid
Var UpdateMode
Var MigrationArg
Var PreviousDirectory

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "此安装包需要 64 位 Windows。"
    SetErrorLevel 1
    Abort
  ${EndIf}
  SetShellVarContext current
  SetRegView 64
  ReadRegStr $PreviousDirectory HKCU "${PRODUCT_KEY}" "InstallDir"
  ${If} $PreviousDirectory != ""
    StrCpy $INSTDIR $PreviousDirectory
  ${EndIf}
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/WAITPID=" $WaitPid
  ClearErrors
  ${GetOptions} $0 "/UPDATE" $1
  ${IfNot} ${Errors}
    StrCpy $UpdateMode "1"
    SetSilent silent
    SetAutoClose true
  ${EndIf}
  !ifdef MIGRATE_TAURI
    ${If} $PreviousDirectory == ""
      StrCpy $MigrationArg "--migrate-tauri"
    ${EndIf}
  !else
    ClearErrors
    ${GetOptions} $0 "/MIGRATE" $1
    ${IfNot} ${Errors}
      StrCpy $MigrationArg "--migrate-tauri"
    ${EndIf}
  !endif
FunctionEnd

Function .onVerifyInstDir
  ${If} $PreviousDirectory != ""
  ${AndIf} $INSTDIR != $PreviousDirectory
    Abort
  ${EndIf}
FunctionEnd

Section "Runvoke 主程序（必选）" MainSection
  SectionIn RO
  InitPluginsDir
  SetOutPath "$PLUGINSDIR\payload"
  File /r "${PAYLOAD_DIR}\*"
  ${If} $PreviousDirectory != ""
  ${AndIf} $INSTDIR != $PreviousDirectory
    MessageBox MB_OK|MB_ICONSTOP "已安装 Runvoke，升级将使用原安装目录。修改目录请先卸载，用户配置会保留。"
    SetErrorLevel 2
    Abort
  ${EndIf}
  ${If} $WaitPid == ""
    nsExec::ExecToLog '"$PLUGINSDIR\payload\Runvoke.Setup.exe" install --source "$PLUGINSDIR\payload" --target "$INSTDIR" $MigrationArg'
  ${Else}
    nsExec::ExecToLog '"$PLUGINSDIR\payload\Runvoke.Setup.exe" install --source "$PLUGINSDIR\payload" --target "$INSTDIR" --waitpid "$WaitPid" $MigrationArg'
  ${EndIf}
  Pop $0
  ${If} $0 != "0"
    ${If} $0 == "10"
      StrCpy $1 "Runvoke 仍在运行，请停止任务并退出应用后重试。"
    ${ElseIf} $0 == "20"
      StrCpy $1 "Windows 未能移除旧 MSIX 版本。新程序和数据备份已保留，请查看日志中的系统错误码。"
    ${ElseIf} $0 == "30"
      StrCpy $1 "配置迁移未完成，请检查配置冲突或数据格式。数据备份已保留。"
    ${Else}
      StrCpy $1 "安装未完成，原配置和可用备份已保留。"
    ${EndIf}
    MessageBox MB_OK|MB_ICONSTOP "$1$\r$\n$\r$\n错误码：$0$\r$\n日志：$LOCALAPPDATA\Runvoke\logs\setup.log"
    SetErrorLevel 1
    Abort
  ${EndIf}
  SetOutPath "$INSTDIR"
  ClearErrors
  WriteUninstaller "$INSTDIR\uninstall.exe"
  WriteRegStr HKCU "${PRODUCT_KEY}" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${PRODUCT_KEY}" "Version" "${APP_VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "Runvoke"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "Runvoke"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\Runvoke.WinUI.exe"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '$\"$INSTDIR\uninstall.exe$\"'
  WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '$\"$INSTDIR\uninstall.exe$\" /S'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
  CreateDirectory "$SMPROGRAMS\Runvoke"
  CreateShortcut "$SMPROGRAMS\Runvoke\Runvoke.lnk" "$INSTDIR\Runvoke.WinUI.exe"
  CreateShortcut "$SMPROGRAMS\Runvoke\卸载 Runvoke.lnk" "$INSTDIR\uninstall.exe"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "程序文件已写入，但卸载入口或快捷方式配置失败。请重试安装。"
    SetErrorLevel 1
    Abort
  ${EndIf}
  ${If} $UpdateMode == "1"
    ClearErrors
    Exec '"$INSTDIR\Runvoke.WinUI.exe"'
    ${If} ${Errors}
      SetErrorLevel 1
      Abort
    ${EndIf}
  ${EndIf}
SectionEnd

Section /o "桌面快捷方式" DesktopSection
  ClearErrors
  CreateShortcut "$DESKTOP\Runvoke.lnk" "$INSTDIR\Runvoke.WinUI.exe"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "桌面快捷方式创建失败，程序文件和用户配置已保留。"
    SetErrorLevel 1
    Abort
  ${EndIf}
SectionEnd

Function un.onInit
  SetShellVarContext current
  SetRegView 64
FunctionEnd

Section "Uninstall"
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  File /oname=Runvoke.Setup.exe "${PAYLOAD_DIR}\Runvoke.Setup.exe"
  nsExec::ExecToLog '"$PLUGINSDIR\Runvoke.Setup.exe" uninstall --target "$INSTDIR"'
  Pop $0
  ${If} $0 != "0"
    MessageBox MB_OK|MB_ICONSTOP "卸载未完成，请先退出 Runvoke。详细原因见 Runvoke 日志目录中的 setup.log。"
    SetErrorLevel 1
    Abort
  ${EndIf}
  ClearErrors
  IfFileExists "$INSTDIR\Runvoke.Setup.exe" 0 +2
    Delete "$INSTDIR\Runvoke.Setup.exe"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "卸载辅助程序仍被占用，请稍后重试。"
    SetErrorLevel 1
    Abort
  ${EndIf}
  Delete "$INSTDIR\uninstall.exe"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "卸载器未能移除，请重试卸载；安装清单已保留。"
    SetErrorLevel 1
    Abort
  ${EndIf}
  Delete "$INSTDIR\install-files.json"
  ${If} ${Errors}
    SetErrorLevel 1
    Abort
  ${EndIf}
  RMDir "$INSTDIR"
  Delete "$DESKTOP\Runvoke.lnk"
  Delete "$SMPROGRAMS\Runvoke\Runvoke.lnk"
  Delete "$SMPROGRAMS\Runvoke\卸载 Runvoke.lnk"
  RMDir "$SMPROGRAMS\Runvoke"
  DeleteRegKey HKCU "${PRODUCT_KEY}"
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
SectionEnd
