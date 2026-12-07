@echo off
setlocal
chcp 65001 >nul
set "AGENTDESK_CHECK_PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if defined PROCESSOR_ARCHITEW6432 set "AGENTDESK_CHECK_PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
"%AGENTDESK_CHECK_PS%" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0Collect-Compatibility.ps1"
set "AGENTDESK_CHECK_RESULT=%errorlevel%"
echo.
if not "%AGENTDESK_CHECK_RESULT%"=="0" echo Collection failed. Keep this window and send the error text.
pause
endlocal & exit /b %AGENTDESK_CHECK_RESULT%
