@echo off
setlocal
if defined VSCMD_VER goto build
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq delims=" %%I in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%I"
if not defined VSROOT exit /b 1
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 exit /b 1
:build
set "OUTPUT=%~1"
if not defined OUTPUT set "OUTPUT=%CD%"
cl.exe /nologo /W4 /WX /O2 /MT /LD "%~dp0mumu_sdk.c" /Fo"%OUTPUT%\mumu_sdk.obj" /Fe:"%OUTPUT%\external_renderer_ipc.dll" /link /IMPLIB:"%OUTPUT%\external_renderer_ipc.lib"
if errorlevel 1 exit /b %errorlevel%
cl.exe /nologo /W4 /WX /O2 /MT "%~dp0mumu_manager.c" /Fo"%OUTPUT%\mumu_manager.obj" /Fe:"%OUTPUT%\..\MuMuManager.exe"
exit /b %errorlevel%
