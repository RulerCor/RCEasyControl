@echo off
setlocal
pushd "%~dp0"
if not defined RC_VC_HOME set "RC_VC_HOME=%ProgramFiles(x86)%\Microsoft Visual Studio\2022\BuildTools"
call "%RC_VC_HOME%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
set "OBJ_DIR=%~1"
if not defined OBJ_DIR set "OBJ_DIR=bin"
if not exist "%OBJ_DIR%" mkdir "%OBJ_DIR%"
cl /nologo /std:c++20 /utf-8 /EHsc /O2 /MT /DWINRT_NO_SOURCE_LOCATION /Brepro /LD /guard:cf Capture.cpp /Fo"%OBJ_DIR%\Capture.obj" /Fe"%OBJ_DIR%\RCEasyControl.Capture.dll" /link /Brepro /DYNAMICBASE /NXCOMPAT /IMPLIB:"%OBJ_DIR%\RCEasyControl.Capture.lib" windowsapp.lib d3d11.lib d3dcompiler.lib user32.lib ole32.lib
exit /b %errorlevel%
