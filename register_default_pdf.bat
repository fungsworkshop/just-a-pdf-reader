@echo off
setlocal
cd /d "%~dp0"
title Just a PDF Reader - Register Default PDF Handler

echo ============================================================
echo   Just a PDF Reader - Register as Default PDF Handler
echo ============================================================
echo.

set "EXE_PATH="
if exist "%~dp0just-a-pdf-reader.exe" set "EXE_PATH=%~dp0just-a-pdf-reader.exe"
if not defined EXE_PATH (
  if exist "%~dp0dist\just-a-pdf-reader.exe" set "EXE_PATH=%~dp0dist\just-a-pdf-reader.exe"
)

if not defined EXE_PATH (
  echo [ERROR] just-a-pdf-reader.exe was not found in this folder or dist\.
  echo Please run build_exe.bat first, or place this script next to just-a-pdf-reader.exe.
  pause
  exit /b 1
)

echo Using executable:
echo   "%EXE_PATH%"
echo.
echo [1/4] Registering ProgID and PDF document icon...
reg add "HKCU\Software\Classes\JustAPDFReader.Document" /ve /d "PDF Document" /f >nul
reg add "HKCU\Software\Classes\JustAPDFReader.Document\DefaultIcon" /ve /d "\"%EXE_PATH%\",0" /f >nul
reg add "HKCU\Software\Classes\JustAPDFReader.Document\shell\open\command" /ve /d "\"%EXE_PATH%\" \"%%1\"" /f >nul

echo [2/4] Registering Open With application entry...
reg add "HKCU\Software\Classes\Applications\just-a-pdf-reader.exe" /v "FriendlyAppName" /d "Just a PDF Reader" /f >nul
reg add "HKCU\Software\Classes\Applications\just-a-pdf-reader.exe\SupportedTypes" /v ".pdf" /d "" /f >nul
reg add "HKCU\Software\Classes\Applications\just-a-pdf-reader.exe\DefaultIcon" /ve /d "\"%EXE_PATH%\",0" /f >nul
reg add "HKCU\Software\Classes\Applications\just-a-pdf-reader.exe\shell\open\command" /ve /d "\"%EXE_PATH%\" \"%%1\"" /f >nul
reg add "HKCU\Software\Classes\.pdf\OpenWithProgids" /v "JustAPDFReader.Document" /t REG_SZ /d "" /f >nul

echo [3/4] Registering Windows Default Apps capabilities...
reg add "HKCU\Software\JustAPDFReader\Capabilities" /v "ApplicationName" /d "Just a PDF Reader" /f >nul
reg add "HKCU\Software\JustAPDFReader\Capabilities" /v "ApplicationDescription" /d "Fast-startup, lightweight PDF reader with full Chinese (CJK) rendering support." /f >nul
reg add "HKCU\Software\JustAPDFReader\Capabilities\FileAssociations" /v ".pdf" /d "JustAPDFReader.Document" /f >nul
reg add "HKCU\Software\RegisteredApplications" /v "JustAPDFReader" /d "Software\JustAPDFReader\Capabilities" /f >nul

echo [4/4] Refreshing Windows Explorer icon and association cache...
if exist "%SystemRoot%\System32\ie4uinit.exe" "%SystemRoot%\System32\ie4uinit.exe" -show >nul 2>nul

echo.
echo ============================================================
echo   Registered Just a PDF Reader successfully!
echo.
echo   Opening Windows Default Apps Settings now:
echo   Click "Set default" next to .pdf to finish confirming.
echo   (Windows 10/11 requires one click in Settings to confirm.)
echo ============================================================
start "" "ms-settings:defaultapps?registeredAppUser=JustAPDFReader"
pause
exit /b 0
