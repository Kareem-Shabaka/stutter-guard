@echo off
setlocal
rem Point PYTHON_EXE at your interpreter, or leave it unset to use python from PATH.
set "PY=python"
if defined PYTHON_EXE set "PY=%PYTHON_EXE%"
if defined PYTHON_EXE goto RUN
if exist "%PY%" goto RUN
python --version >nul 2>&1
if %errorlevel% equ 0 goto RUN
echo [!] Python 3 not found.
pause
exit /b 1

:RUN
cd /d "%~dp0"
"%PY%" latency_harvester.py %*
