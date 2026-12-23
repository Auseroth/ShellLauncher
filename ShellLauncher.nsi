!include "FileFunc.nsh"
!include "WordFunc.nsh"
!include "x64.nsh"

!insertmacro GetParameters
!insertmacro GetOptions
!insertmacro WordReplace

; Keep in sync with AssemblyVersion in ShellLauncher.csproj (release tag = v3.0.1)
!define VERSION "3.0.1.0"

!define APPNAME "ShellLauncher"
!define EXENAME "ShellLauncher.exe"
!define INSTALLDIR "$PROGRAMFILES\${APPNAME}"
!define NSIS_OUTPUT_DIR "C:\\temp file transfer\\9.VisualStudio\\exe wrapper scripts\\NSIS Output"
!define SOLUTION_OUTPUT_DIR "C:\\temp file transfer\\9.VisualStudio\\field testing\\ShellLauncher"

Outfile "${NSIS_OUTPUT_DIR}\\${APPNAME}_Install.exe"
!system 'cmd /C if not exist "${SOLUTION_OUTPUT_DIR}" mkdir "${SOLUTION_OUTPUT_DIR}"'
!system 'cmd /C copy /Y "${__FILE__}" "${SOLUTION_OUTPUT_DIR}\\${APPNAME}.nsi" >nul'
!finalize 'cmd /C copy /Y "%1" "${SOLUTION_OUTPUT_DIR}\\${APPNAME}_Install.exe" >nul'
InstallDir "${INSTALLDIR}"

RequestExecutionLevel admin

SilentInstall silent
SilentUninstall silent

Page instfiles

Function CloseAppIfRunning
    ; Force kill the running apps using taskkill (runs as admin, most reliable)
    nsExec::ExecToLog 'taskkill /F /IM "${EXENAME}"'
    nsExec::ExecToLog 'taskkill /F /IM "ShellTaskbar.exe"'
    Sleep 1000
FunctionEnd

; Running app + existing install: stage this installer for ShellLauncher's update-at-restart logic.
Function StageUpdate
    CreateDirectory "$INSTDIR\staging"
    CopyFiles /SILENT "$EXEPATH" "$INSTDIR\staging\${APPNAME}_Install.exe"
    ${WordReplace} "$INSTDIR\staging\${APPNAME}_Install.exe" "\" "/" "+*" $R2
    FileOpen $R3 "$INSTDIR\update.pending.tmp" w
    FileWrite $R3 '{"TagName":"v${VERSION}","StagedAssetPath":"$R2","AssetName":"${APPNAME}_Install.exe","CreatedUtc":"2000-01-01T00:00:00Z"}'
    FileClose $R3
    Delete "$INSTDIR\update.pending"
    Rename "$INSTDIR\update.pending.tmp" "$INSTDIR\update.pending"
FunctionEnd

;--------------------------------
; Version Information
;--------------------------------
VIProductVersion "${VERSION}"
VIAddVersionKey "CompanyName" "Austin Sharman"
VIAddVersionKey "LegalCopyright" "Copyright (c) 2026 Austin Sharman. All rights reserved."
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "Author" "Austin Sharman"
VIAddVersionKey "FileDescription" "App to launch and monitor any number of apps, designed to be ran as a custom shell app Written By Austin Sharman"
VIAddVersionKey "InternalName" "${APPNAME}"

;--------------------------------
; Installer Icon
;--------------------------------
Icon "C:\\temp file transfer\\9.VisualStudio\\field testing\\ShellLauncher\\ShellLauncher\\bin\\Release\\net8.0\\publish\\win-x86\\ShellLauncher\\Shell_dark.ico"

Section "Install"
    ; /APPLY is passed by ShellLauncher when it launches the staged installer on restart
    ClearErrors
    ${GetParameters} $R0
    ${GetOptions} $R0 "/APPLY" $R1
    IfErrors 0 doInstall

    ; No /APPLY: if ShellLauncher is installed and running, stage instead of killing it
    IfFileExists "$INSTDIR\${EXENAME}" 0 doInstall
    nsExec::Exec 'cmd /c tasklist /FI "IMAGENAME eq ${EXENAME}" /NH | find /I "${EXENAME}"'
    Pop $0
    StrCmp $0 "0" 0 doInstall
    Call StageUpdate
    Return

    doInstall:
    CreateDirectory "$INSTDIR"
    FileOpen $0 "$INSTDIR\update.lock" w
    FileClose $0
    Call CloseAppIfRunning

    SetOutPath "$INSTDIR"

    ; Copy all files EXCEPT .pdb and .pdb-related files
    File /r /x "*.pdb" "C:\temp file transfer\9.VisualStudio\field testing\ShellLauncher\ShellLauncher\bin\Release\net8.0\publish\win-x86\ShellLauncher\*.*"

    ; Write uninstaller
    WriteUninstaller "$INSTDIR\Uninstall.exe"

    ; start menu shortcuts
    SetShellVarContext all
    CreateDirectory "$SMPROGRAMS\${APPNAME}"
    CreateShortcut "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk" "$INSTDIR\${EXENAME}" "/c"

    ; Write registry info
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayName" "${APPNAME}"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "UninstallString" "$\"$INSTDIR\Uninstall.exe$\""
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayIcon" "$INSTDIR\${EXENAME}"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayVersion" "${VERSION}"
    WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "NoModify" 1
    WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "NoRepair" 1

    ;powershell enableShell
    nsExec::ExecToLog 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\resources\EnableShell.ps1"'

    ; schedule autologon checker task
    nsExec::ExecToLog 'schtasks /Create /TN "AutoLoginChecker" /TR "powershell.exe -ExecutionPolicy Bypass -File \"C:\Program Files (x86)\ShellLauncher\resources\autologin.ps1\"" /SC ONLOGON /RU SYSTEM /rl HIGHEST /f'

    Delete "$INSTDIR\update.lock"

SectionEnd


Section "Uninstall"

    ;powershell DisableShell
    nsExec::ExecToLog 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\resources\DisableShell.ps1"'

    ; Remove files
    Delete "$INSTDIR\*.*"
    RMDir /r "$INSTDIR"

    ; delete start menu shortcuts
    setshellvarcontext all
    Delete "$SMPROGRAMS\${APPNAME}\${APPNAME}.lnk"
    RMDir "$SMPROGRAMS\${APPNAME}"

    DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"
    nsExec::ExecToLog 'schtasks /Delete /TN "AutoLoginChecker" /F'
    nsExec::ExecToLog 'schtasks /Delete /TN "ShellLauncherMandatoryRestart" /F'
    nsExec::ExecToLog 'shutdown.exe /a'

SectionEnd
