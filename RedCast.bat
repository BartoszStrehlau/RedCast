@echo off
setlocal
rem RedCast - low-latency viewer for the RedMagic / nubia wired cast (the phone's own bubble + touchpad mode).
rem No exe and nothing to install: this compiles RedCast.cs in memory with the C# compiler that ships
rem with Windows, and uses adb plus the FFmpeg and SDL3 DLLs from scrcpy (in the "bin" folder next to this bat).
rem
rem Options: --fullscreen  --game (real mouse and keyboard)  --bitrate N (Mbit/s, default 16)  --fps N (60/90/120/144)  --native  --no-audio  --no-control  --game-panel

set "RC_SRC=%~dp0RedCast.cs"
rem scrcpy's files: "bin" next to this bat, or this folder itself, or the folder named in SCRCPY_DIR.
set "RC_DIR=%~dp0bin\"
if not exist "%RC_DIR%SDL3.dll" set "RC_DIR=%~dp0"
if not exist "%RC_DIR%SDL3.dll" if defined SCRCPY_DIR set "RC_DIR=%SCRCPY_DIR%\"
if not exist "%RC_DIR%SDL3.dll" (
  echo scrcpy's files were not found. They belong in the "bin" folder next to this bat, or set SCRCPY_DIR.
  pause
  exit /b 1
)
if not exist "%RC_SRC%" (
  echo RedCast.cs is missing. It must be next to this bat.
  pause
  exit /b 1
)
set "RC_ARGS=%*"

rem The DLLs are 64-bit, so use 64-bit PowerShell even when started from a 32-bit program.
set "RC_PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "RC_PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"

"%RC_PS%" -NoProfile -Command "$d=$env:RC_DIR; $s=[IO.File]::ReadAllText($env:RC_SRC); foreach($n in 'avcodec','avutil'){ $f=Get-ChildItem -LiteralPath $d -Filter ($n+'-*.dll') | Select-Object -First 1; if(-not $f){ Write-Host ('Missing '+$n+' DLL in '+$d); exit 2 }; $s=$s -replace ($n+'-\d+\.dll'),$f.Name }; Add-Type -TypeDefinition $s -ReferencedAssemblies System.dll,System.Core.dll,Microsoft.VisualBasic.dll; $a=@('--dir',$d)+@($env:RC_ARGS -split ' ' | Where-Object { $_ }); exit [RedCast.Program]::Main([string[]]$a)"
if errorlevel 1 pause
