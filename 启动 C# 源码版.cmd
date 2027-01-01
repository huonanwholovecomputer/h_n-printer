@echo off
setlocal
chcp 65001 >nul

rem Launch the C# desktop app from source.
rem Double-click this file: it loads desktop_dotnet\tools\env.ps1 first
rem (adds D:\dotnet-sdk, clears dead proxies, picks Python 3.12), then runs
rem `dotnet run` for Hn.Desktop. On build/launch failure the window pauses
rem so the error stays readable.

set "ROOT=%~dp0"
set "ENV_PS1=%ROOT%desktop_dotnet\tools\env.ps1"
set "PROJ=%ROOT%desktop_dotnet\src\Hn.Desktop\Hn.Desktop.csproj"

if not exist "%ENV_PS1%" (
    echo [ERROR] env.ps1 not found: "%ENV_PS1%"
    pause
    exit /b 1
)
if not exist "%PROJ%" (
    echo [ERROR] Hn.Desktop.csproj not found: "%PROJ%"
    pause
    exit /b 1
)

rem Prefer PowerShell 7+ (pwsh); fall back to Windows PowerShell 5.1.
set "PS=powershell"
where pwsh >nul 2>nul && set "PS=pwsh"

echo [launcher] Using %PS%
echo [launcher] Starting Hn.Desktop from source...
"%PS%" -NoLogo -NoProfile -ExecutionPolicy Bypass -Command ". '%ENV_PS1%'; if (-not $?) { exit 1 }; dotnet run --project '%PROJ%'"
set "RC=%ERRORLEVEL%"

if not "%RC%"=="0" (
    echo.
    echo [ERROR] Source launch failed with exit code %RC%. See messages above.
    pause
)
endlocal & exit /b %RC%
