@echo off
rem ===========================================================================
rem  install-plugin.cmd  -  adds Bedrock to a Win10XPE builder folder, so the
rem  rescue USB Win10XPE builds (real Explorer desktop, from your own Windows ISO)
rem  has Bedrock on its desktop, taskbar and Start menu.
rem
rem  Usage:  install-plugin.cmd "C:\Win10XPE"
rem  Finds Bedrock.exe next to this script, or two folders up (the repo root).
rem ===========================================================================
setlocal EnableExtensions
set "HERE=%~dp0"
set "XPE=%~1"
if "%XPE%"=="" set /p "XPE=Win10XPE folder (the one with Win10XPE.exe): "
if not exist "%XPE%\Projects" (
    echo ERROR: "%XPE%" does not look like a Win10XPE folder ^(no Projects folder^).
    echo Download Win10XPE from https://win10xpe.sourceforge.io and unpack it first.
    pause & exit /b 1
)

set "SRC="
for %%D in ("%HERE%" "%HERE%..\..\") do if not defined SRC if exist "%%~D\Bedrock.exe" set "SRC=%%~fD"
if not defined SRC (
    echo ERROR: Bedrock.exe not found. Build it with Build.cmd, or put the released
    echo Bedrock.exe next to this script, then run this again.
    pause & exit /b 1
)

set "DEST=%XPE%\Projects\Win10XPE\Apps\Backup"
if not exist "%DEST%\Bedrock" mkdir "%DEST%\Bedrock"
copy /y "%HERE%Bedrock_XPE.Script" "%DEST%\" >nul || (echo copy failed & pause & exit /b 1)
copy /y "%SRC%\Bedrock.exe" "%DEST%\Bedrock\" >nul
if exist "%SRC%\chntpw.exe" copy /y "%SRC%\chntpw.exe" "%DEST%\Bedrock\" >nul
for %%F in (smartctl.exe drivedb.h smartctl-NOTICE.txt) do if exist "%SRC%\%%F" copy /y "%SRC%\%%F" "%DEST%\Bedrock\" >nul
if exist "%SRC%\net-drivers" xcopy /e /i /y /q "%SRC%\net-drivers" "%DEST%\Bedrock\net-drivers\" >nul
if exist "%SRC%\extra-tools" xcopy /e /i /y /q "%SRC%\extra-tools" "%DEST%\Bedrock\extra-tools\" >nul
if exist "%SRC%\tools-menu.txt" copy /y "%SRC%\tools-menu.txt" "%DEST%\Bedrock\" >nul

echo.
echo  Bedrock added to Win10XPE:  %DEST%
echo  Next: open Win10XPE.exe ^(PEBakery^), check Apps ^> Backup ^> Bedrock is ticked,
echo  add Components ^> MS PowerShell from the Win10XPE Addon pack, then press Build.
echo  See README.md, "Windows-desktop rescue USB", for the recommended free tools.
pause
