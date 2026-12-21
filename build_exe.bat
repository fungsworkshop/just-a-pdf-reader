@echo off
setlocal
cd /d "%~dp0"
title Just a PDF Reader - Native C# .NET 8 Fast-Startup Builder

echo ============================================================
echo   Just a PDF Reader - Native Windows .exe Builder
echo   C# .NET 8 WPF + Windows.Data.Pdf (~0.25s instant startup)
echo ============================================================
echo.

set "DOTNET_EXE="
set "HAS_NET8_SDK=0"

call :locate_dotnet
if "%HAS_NET8_SDK%"=="1" goto :do_build

echo [INFO] .NET 8 SDK was not detected.
where winget >nul 2>nul
if errorlevel 1 goto :no_winget

echo [1/2] Installing .NET 8 SDK automatically via winget...
winget install --id Microsoft.DotNet.SDK.8 -e --accept-source-agreements --accept-package-agreements
if errorlevel 1 (
  echo [WARN] winget returned a non-zero exit code. Checking if .NET 8 SDK is now available...
)

set "PATH=%ProgramFiles%\dotnet;%PATH%"
call :locate_dotnet
if "%HAS_NET8_SDK%"=="1" goto :do_build

echo [ERROR] .NET 8 SDK is still not detected after winget install.
echo If installation just finished, close this window and double-click build_exe.bat once more.
echo Or install manually from: https://dotnet.microsoft.com/download/dotnet/8.0
pause
exit /b 1

:no_winget
echo [ERROR] Neither .NET 8 SDK nor winget was found on this PC.
echo Please download and install .NET 8 SDK from:
echo   https://dotnet.microsoft.com/download/dotnet/8.0
echo Then double-click build_exe.bat again.
pause
exit /b 1

:do_build
echo [2/2] Restoring packages and compiling native just-a-pdf-reader.exe...
"%DOTNET_EXE%" publish JustAPDFReader.csproj -c Release -r win-x64 -o dist
if errorlevel 1 (
  echo [ERROR] dotnet publish failed. Check messages above.
  pause
  exit /b 1
)

echo.
if exist "dist\just-a-pdf-reader.exe" (
  echo ============================================================
  echo   SUCCESS! Instant-startup native .exe is ready at:
  echo   %cd%\dist\just-a-pdf-reader.exe
  echo ============================================================
) else (
  echo [ERROR] Build did not produce dist\just-a-pdf-reader.exe.
)
pause
exit /b 0

:locate_dotnet
set "DOTNET_EXE="
set "HAS_NET8_SDK=0"
for /f "delims=" %%I in ('where dotnet 2^>nul') do (
  if not defined DOTNET_EXE set "DOTNET_EXE=%%I"
)
if not defined DOTNET_EXE (
  if exist "%ProgramFiles%\dotnet\dotnet.exe" set "DOTNET_EXE=%ProgramFiles%\dotnet\dotnet.exe"
)
if defined DOTNET_EXE (
  "%DOTNET_EXE%" --list-sdks 2>nul | findstr /r "^8\." >nul
  if not errorlevel 1 set "HAS_NET8_SDK=1"
)
exit /b 0
