@echo off
setlocal
cd /d "%~dp0"

echo.
echo  LandMark - Bookmark your clients. Land at zero every launch.
echo  -----------------------------------------------------------
echo.

where dotnet >nul 2>nul
if errorlevel 1 goto :nosdk
dotnet --list-sdks | findstr /r /c:"^1[0-9]\." >nul
if errorlevel 1 goto :nosdk

rem Maintainer step: EVE's rules (EULA, ToS, Third Party Policies, Botting) must be unchanged since the last
rem review. The check script isn't part of the public repo, so this is skipped when it's missing.
if not exist "%~dp0..\..\tools\check-eula.ps1" goto :eulaskip
echo Checking EVE's EULA and rule pages for changes...
pwsh -NoProfile -File "%~dp0..\..\tools\check-eula.ps1"
if errorlevel 2 (
    echo Couldn't reach the EULA pages to check them. Continuing, but check them before releasing this build.
) else if errorlevel 1 (
    goto :eulachanged
)
echo.
:eulaskip

rem The app is LandMark.App (Avalonia, shared with the Mac), built for Windows.
set "PROJ=LandMark.App\LandMark.App.csproj"
set "TFM=net10.0-windows10.0.19041.0"
rem Finished files are also copied to the output folder (output\macos holds the Mac builds).
for %%o in ("%~dp0output\windows") do set "OUT=%%~fo"

rem Read the version from LandMark.App.csproj, for the installer's name and details.
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content '%PROJ%')).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1"`) do set "APPVER=%%v"
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content '%PROJ%')).Project.PropertyGroup.FileVersion | Where-Object { $_ } | Select-Object -First 1"`) do set "FILEVER=%%v"
if not defined APPVER set "APPVER=0.0.0"
if not defined FILEVER set "FILEVER=0.0.0.0"
echo Version %APPVER%
echo.

if /i "%~1"=="small" goto :small

echo Building a standalone LandMark.exe that runs without .NET installed...
dotnet publish "%PROJ%" -f %TFM% -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
if errorlevel 1 goto :failed
goto :installer

:small
echo Building a small LandMark.exe (needs the .NET 10 Desktop Runtime on each PC)...
dotnet publish "%PROJ%" -f %TFM% -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
if errorlevel 1 goto :failed
if not exist "%OUT%" mkdir "%OUT%"
copy /y "publish\LandMark.exe" "%OUT%\LandMark-%APPVER%-small.exe" >nul
if errorlevel 1 goto :failed
echo.
echo Done: %OUT%\LandMark-%APPVER%-small.exe
echo (The installer is only made for the standalone build.)
echo.
pause
exit /b 0

:installer
if not exist "%OUT%" mkdir "%OUT%"
copy /y "publish\LandMark.exe" "%OUT%\LandMark-%APPVER%.exe" >nul
if errorlevel 1 goto :failed

rem Find Inno Setup 6's compiler.
set "ISCC="
for /f "delims=" %%i in ('where ISCC.exe 2^>nul') do if not defined ISCC set "ISCC=%%i"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"

if not defined ISCC (
  echo.
  echo Inno Setup 6 wasn't found, so the installer step was skipped.
  echo Install it from https://jrsoftware.org/isinfo.php and run build.bat again to make the installer.
  echo.
  echo Done: %OUT%\LandMark-%APPVER%.exe
  echo.
  pause
  exit /b 0
)

echo.
echo Building the installer...
"%ISCC%" /Q "/DAppVersion=%APPVER%" "/DFileVersion=%FILEVER%" "/DSourceExe=%~dp0publish\LandMark.exe" "/DOutputDir=%~dp0dist" installer\landmark.iss
if errorlevel 1 goto :failed
copy /y "dist\LandMark-%APPVER%-setup.exe" "%OUT%\" >nul
if errorlevel 1 goto :failed

echo.
echo Done.
echo.
echo     Installer: %OUT%\LandMark-%APPVER%-setup.exe
echo     App only:  %OUT%\LandMark-%APPVER%.exe
echo.
echo Windows may warn before running the installer the first time, because it isn't code-signed.
echo Choose "More info", then "Run anyway".
echo.
pause
exit /b 0

:nosdk
echo The .NET 10 SDK wasn't found. Install it once from:
echo.
echo     https://dotnet.microsoft.com/download/dotnet/10.0
echo.
echo Choose the Windows "x64" installer under SDK, then run build.bat again.
echo.
pause
exit /b 1

:failed
echo.
echo The build didn't finish. Copy the messages above and send them over so they can be fixed.
echo.
pause
exit /b 1

:eulachanged
echo.
echo A rule page changed since the last EULA review. Re-check the review and update
echo check-eula.ps1 before building.
echo.
pause
exit /b 1
