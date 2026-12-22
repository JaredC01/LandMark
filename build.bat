@echo off
setlocal
cd /d "%~dp0" || exit /b 1

echo.
echo  LandMark - Bookmark your clients. Land at zero every launch.
echo  -----------------------------------------------------------
echo.

where dotnet >nul 2>nul
if errorlevel 1 goto :nosdk
dotnet --list-sdks | findstr /r /c:"^1[0-9]\." >nul
if errorlevel 1 goto :nosdk

if exist "%~dp0..\..\tools\release.py" goto :export
if exist "%~dp0..\..\EULA-REVIEW.md" goto :export
if exist "%~dp0..\..\tools\check-eula.ps1" (
    pwsh -NoProfile -File "%~dp0..\..\tools\check-eula.ps1"
    if errorlevel 1 goto :failed
) else (
    if exist "%~dp0..\..\AGENTS.md" goto :export
)

rem The app is LandMark.App (Avalonia, shared with the Mac), built for Windows.
set "PROJ=LandMark.App\LandMark.App.csproj"
set "TFM=net10.0-windows10.0.19041.0"
rem Finished files are also copied to the output folder (output\macos holds the Mac builds).
for %%o in ("%~dp0output\windows") do set "OUT=%%~fo"

set "APPVER="
set "FILEVER="
rem Read the version from LandMark.App.csproj, for the installer's name and details.
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content '%PROJ%')).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1"`) do set "APPVER=%%v"
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "([xml](Get-Content '%PROJ%')).Project.PropertyGroup.FileVersion | Where-Object { $_ } | Select-Object -First 1"`) do set "FILEVER=%%v"
if not defined APPVER goto :failed
if not defined FILEVER goto :failed
set "BUILDID="
for /f %%g in ('powershell -NoProfile -Command "[guid]::NewGuid().ToString()"') do set "BUILDID=%%g"
if not defined BUILDID goto :failed
set "STAGE=%~dp0publish\%BUILDID%"
mkdir "%STAGE%" || goto :failed
echo Version %APPVER%
echo.

if /i "%~1"=="small" (
    for %%f in ("%OUT%\LandMark-%APPVER%-small.zip" "%OUT%\LandMark-%APPVER%-small.exe") do (
        if exist "%%~f" del /f /q "%%~f"
        if exist "%%~f" goto :failed
    )
    goto :small
)

rem Never leave an older build of this version beside a new one: a failed step leaves no file to mistake for it.
for %%f in ("%OUT%\LandMark-%APPVER%-setup.exe" "%OUT%\LandMark-%APPVER%-windows-x64.zip" "%OUT%\LandMark-%APPVER%.exe") do (
    if exist "%%~f" del /f /q "%%~f"
    if exist "%%~f" goto :failed
)

echo Building a standalone LandMark.exe that runs without .NET installed...
dotnet publish "%PROJ%" -f %TFM% -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o "%STAGE%"
if errorlevel 1 goto :failed
if not exist "%STAGE%\LandMark.exe" goto :failed
rem SoundTouch (pitch, LGPL) stays a separate file beside LandMark.exe so it can be replaced.
if not exist "%STAGE%\SoundTouchDLL_x64.dll" goto :failed
set "ZIPNAME=LandMark-%APPVER%-windows-x64"
goto :installer

:small
echo Building a small LandMark.exe (needs the .NET 10 Desktop Runtime on each PC)...
dotnet publish "%PROJ%" -f %TFM% -c Release -r win-x64 --self-contained false -p:DebugType=None -p:DebugSymbols=false -p:PublishSingleFile=true -o "%STAGE%"
if errorlevel 1 goto :failed
if not exist "%STAGE%\LandMark.exe" goto :failed
if not exist "%STAGE%\SoundTouchDLL_x64.dll" goto :failed
set "ZIPNAME=LandMark-%APPVER%-small"
call :makezip
if errorlevel 1 goto :failed
call :publish "%ZIPNAME%.zip"
if errorlevel 1 goto :badcopy
echo.
echo Done: %OUT%\%ZIPNAME%.zip
echo (The installer is only made for the standalone build.)
echo.
pause
exit /b 0

:installer
if /i "%~1"=="portable" goto :portable

rem Find Inno Setup 6's compiler.
set "ISCC="
for /f "delims=" %%i in ('where ISCC.exe 2^>nul') do if not defined ISCC set "ISCC=%%i"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"

if not defined ISCC (
  echo Inno Setup 6 is required. Use build.bat portable for the portable zip alone.
  goto :failed
)

echo Building the installer...
"%ISCC%" /Q "/DAppVersion=%APPVER%" "/DFileVersion=%FILEVER%" "/DSourceExe=%STAGE%\LandMark.exe" "/DSourceDir=%STAGE%" "/DOutputDir=%STAGE%" installer\landmark.iss
if errorlevel 1 goto :failed
if not exist "%STAGE%\LandMark-%APPVER%-setup.exe" goto :failed
rem Build the whole set in the stage folder first; copy it to the output folder only once all of it exists.
call :makezip
if errorlevel 1 goto :failed
call :publish "LandMark-%APPVER%-setup.exe"
if errorlevel 1 goto :badcopy
call :publish "%ZIPNAME%.zip"
if errorlevel 1 goto :badcopy
echo.
echo Done.
echo.
echo     Installer: %OUT%\LandMark-%APPVER%-setup.exe
echo     Portable:  %OUT%\%ZIPNAME%.zip
echo.
echo Windows may warn before running the installer the first time, because it isn't code-signed.
echo Choose "More info", then "Run anyway".
echo.
pause
exit /b 0

:portable
call :makezip
if errorlevel 1 goto :failed
call :publish "%ZIPNAME%.zip"
if errorlevel 1 goto :badcopy
exit /b 0

:makezip
rem One folder with LandMark.exe, SoundTouch beside it and SoundTouch's license, zipped in the stage folder.
set "ZIPDIR=%STAGE%\zip\%ZIPNAME%"
mkdir "%ZIPDIR%\licenses"
if errorlevel 1 exit /b 1
copy /y "%STAGE%\LandMark.exe" "%ZIPDIR%\LandMark.exe" >nul
if errorlevel 1 exit /b 1
copy /y "%STAGE%\SoundTouchDLL_x64.dll" "%ZIPDIR%\SoundTouchDLL_x64.dll" >nul
if errorlevel 1 exit /b 1
copy /y "native\soundtouch\COPYING.TXT" "%ZIPDIR%\licenses\SoundTouch-COPYING.txt" >nul
if errorlevel 1 exit /b 1
copy /y "native\soundtouch\README.md" "%ZIPDIR%\licenses\SoundTouch-README.md" >nul
if errorlevel 1 exit /b 1
rem Windows' own tar (bsdtar) writes the zip; another tar earlier on PATH may not.
"%SystemRoot%\System32\tar.exe" -a -cf "%STAGE%\%ZIPNAME%.zip" -C "%STAGE%\zip" "%ZIPNAME%"
if errorlevel 1 exit /b 1
if not exist "%STAGE%\%ZIPNAME%.zip" exit /b 1
exit /b 0

:publish
rem Copies one finished file from the stage folder to the output folder and compares the copy byte for byte.
if not exist "%OUT%" mkdir "%OUT%"
copy /y "%STAGE%\%~1" "%OUT%\%~1" >nul
if errorlevel 1 exit /b 1
fc /b "%STAGE%\%~1" "%OUT%\%~1" >nul
if errorlevel 1 exit /b 1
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

:badcopy
rem A copy that doesn't match its build is removed, with the rest of this version's output, so no partial set is left.
for %%f in ("%OUT%\LandMark-%APPVER%-setup.exe" "%OUT%\LandMark-%APPVER%-windows-x64.zip" "%OUT%\LandMark-%APPVER%.exe" "%OUT%\LandMark-%APPVER%-small.zip" "%OUT%\LandMark-%APPVER%-small.exe") do if exist "%%~f" del /f /q "%%~f"
echo Copying to %OUT% failed.

:failed
echo.
echo The build didn't finish. Copy the messages above and send them over so they can be fixed.
echo.
pause
exit /b 1

:export
echo Build from a verified source export.
exit /b 1
