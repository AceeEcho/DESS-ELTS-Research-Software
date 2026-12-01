@echo off
setlocal
cd /d "%~dp0"
set "BENCH_PY=turret\tracker_bench\.venv\Scripts\python.exe"
if not exist "%BENCH_PY%" (
    py -3 -m venv turret\tracker_bench\.venv
    if errorlevel 1 goto failed
)
"%BENCH_PY%" -c "import serial; assert serial.VERSION == '3.5'" >nul 2>nul
if errorlevel 1 (
    "%BENCH_PY%" -m pip install --disable-pip-version-check --only-binary=:all: pyserial==3.5
    if errorlevel 1 goto failed
)
"%BENCH_PY%" -B -m turret.tracker_bench.bench %*
if errorlevel 1 goto failed
exit /b 0

:failed
echo ELTS Tracker Bench could not start. Check the message above.
pause
exit /b 1
