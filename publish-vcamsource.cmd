@echo off
setlocal
rem Publishes the media source COM DLL with NativeAOT into the virtualcam folder.
rem Requirements: Visual Studio 2022 C++ build tools AND a Windows 11 SDK
rem (the NativeAOT linker needs the SDK import libraries such as advapi32.lib).

cd /d "%~dp0"

dotnet publish src\VL.Video.VCamSource\VL.Video.VCamSource.csproj -c Release -o virtualcam --nologo
if not errorlevel 1 goto ok

rem Some machines fail to locate the MSVC linker automatically (vswhere is not
rem on the PATH). Retry inside the VS developer environment using its tools.
set VSDEVCMD="%ProgramFiles%\Microsoft Visual Studio\2022\Community\Common7\Tools\VsDevCmd.bat"
if not exist %VSDEVCMD% set VSDEVCMD="%ProgramFiles%\Microsoft Visual Studio\2022\Professional\Common7\Tools\VsDevCmd.bat"
if not exist %VSDEVCMD% set VSDEVCMD="%ProgramFiles%\Microsoft Visual Studio\2022\Enterprise\Common7\Tools\VsDevCmd.bat"
if not exist %VSDEVCMD% (
    echo Publish failed and no Visual Studio developer environment was found.
    exit /b 1
)

echo Retrying inside the Visual Studio developer environment...
call %VSDEVCMD% -arch=amd64 -no_logo
dotnet publish src\VL.Video.VCamSource\VL.Video.VCamSource.csproj -c Release -o virtualcam -p:IlcUseEnvironmentalTools=true --nologo
if errorlevel 1 exit /b 1

:ok
echo.
echo Published virtualcam\VL.Video.VCamSource.dll
