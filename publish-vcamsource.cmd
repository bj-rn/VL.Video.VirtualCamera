@echo off
setlocal
rem Publishes the media source COM DLL with NativeAOT into the virtualcam folder.
rem Requirements: Visual Studio 2022 or later with the C++ build tools AND a Windows 11 SDK
rem (the NativeAOT linker needs the SDK import libraries such as advapi32.lib).

cd /d "%~dp0"

rem The MSVC scripts call vswhere.exe by name. Put its folder in front of the PATH.
set "VSWHERE_DIR=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
if exist "%VSWHERE_DIR%\vswhere.exe" set "PATH=%VSWHERE_DIR%;%PATH%"

dotnet publish src\VL.Video.VCamSource\VL.Video.VCamSource.csproj -c Release -o virtualcam --nologo
if not errorlevel 1 goto ok

rem Some machines do not find the MSVC linker automatically. Find the newest
rem Visual Studio with the C++ tools and retry inside its developer environment.
set "VSDEVCMD="
if not exist "%VSWHERE_DIR%\vswhere.exe" goto novs
for /f "usebackq delims=" %%i in (`vswhere.exe -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSDEVCMD=%%i\Common7\Tools\VsDevCmd.bat"
if defined VSDEVCMD if exist "%VSDEVCMD%" goto retry
:novs
echo Publish failed and no Visual Studio developer environment was found.
exit /b 1

:retry
echo Retrying inside the Visual Studio developer environment...
call "%VSDEVCMD%" -arch=amd64 -no_logo
dotnet publish src\VL.Video.VCamSource\VL.Video.VCamSource.csproj -c Release -o virtualcam -p:IlcUseEnvironmentalTools=true --nologo
if errorlevel 1 exit /b 1

:ok
echo.
echo Published virtualcam\VL.Video.VCamSource.dll
