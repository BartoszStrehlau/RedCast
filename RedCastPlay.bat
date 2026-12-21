@echo off
setlocal
rem RedCast Play - small control panel: starts a game through scrcpy and switches the phone's cooling.
rem No exe and nothing to install: this compiles RedCastPlay.cs in memory with the C# compiler that ships
rem with Windows, and uses scrcpy.exe and adb.exe from the "bin" folder next to this bat.

set "RCP_SRC=%~dp0RedCastPlay.cs"
rem scrcpy's files: "bin" next to this bat, or this folder itself, or the folder named in SCRCPY_DIR.
set "RCP_DIR=%~dp0bin\"
if not exist "%RCP_DIR%scrcpy.exe" set "RCP_DIR=%~dp0"
if not exist "%RCP_DIR%scrcpy.exe" if defined SCRCPY_DIR set "RCP_DIR=%SCRCPY_DIR%\"
if not exist "%RCP_DIR%scrcpy.exe" (
  echo scrcpy.exe was not found. It belongs in the "bin" folder next to this bat, or set SCRCPY_DIR.
  pause
  exit /b 1
)
if not exist "%RCP_SRC%" (
  echo RedCastPlay.cs is missing. It must be next to this bat.
  pause
  exit /b 1
)
set "RCP_ARGS=%*"

rem Use 64-bit PowerShell even when started from a 32-bit program.
set "RCP_PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "RCP_PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"

"%RCP_PS%" -NoProfile -Command "$d=$env:RCP_DIR; $s=[IO.File]::ReadAllText($env:RCP_SRC); Add-Type -TypeDefinition $s -ReferencedAssemblies System.dll,System.Core.dll,System.Windows.Forms.dll,System.Drawing.dll; $a=@('--dir',$d)+@($env:RCP_ARGS -split ' ' | Where-Object { $_ }); exit [RedCastPlay.Program]::Main([string[]]$a)"
if errorlevel 1 pause
