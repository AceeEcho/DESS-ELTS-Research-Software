@echo off
setlocal
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules;%PSModulePath%"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\start-tracker-bench.ps1" %*
if errorlevel 1 goto failed
exit /b 0

:failed
echo ELTS Tracker Bench could not start. Check the message above.
pause
exit /b 1
