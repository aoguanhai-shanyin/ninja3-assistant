@echo off
setlocal
cd /d "%~dp0"
if not defined MUMU_EDITOR_REPO for %%I in ("%~dp0..\..\..") do set "MUMU_EDITOR_REPO=%%~fI"
cd /d "%MUMU_EDITOR_REPO%"
if "%~1"=="--legacy" goto python_editor
if "%~1"=="--smoke-ui" goto python_editor
if "%~1"=="--smoke-rule" goto python_editor
set "DEBUGGER_EXE=%MUMU_EDITOR_REPO%\build\Ninja3AttackDebugger\Ninja3AttackDebugger.exe"
if exist "%DEBUGGER_EXE%" goto launch_winui
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%MUMU_EDITOR_REPO%\tools\build\build_attack_debugger.ps1"
if errorlevel 1 goto build_failed
:launch_winui
start "" "%DEBUGGER_EXE%" --boss-debugger %*
exit /b 0
:build_failed
echo Failed to build the WinUI attack debugger. See the build output above.
pause
exit /b 1
:python_editor
if exist "%MUMU_EDITOR_REPO%\.venv\Scripts\python.exe" (
  "%MUMU_EDITOR_REPO%\.venv\Scripts\python.exe" -m tools.replay.hayabusa_editor.debugger %*
) else (
  python -m tools.replay.hayabusa_editor.debugger %*
)
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" if "%~1"=="" pause
exit /b %RC%
