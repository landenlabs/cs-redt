@echo off
setlocal

:: Usage: build.bat [destination-bin-dir]
::   Destination defaults to the BINDIR environment variable.
::   Builds REDT and installs it as <dest>\redt.exe
::   MSBuild is taken from the MSBUILD environment variable, else located with vswhere.

set "PROG=redt"
set "CONFIG=Debug"

set "DEST=%~1"
if "%DEST%"=="" set "DEST=%BINDIR%"

if "%DEST%"=="" (
    echo ERROR: No destination given and BINDIR environment variable is not set.
    goto :usage
)
:: Strip quotes and trailing backslash
set "DEST=%DEST:"=%"
if "%DEST:~-1%"=="\" set "DEST=%DEST:~0,-1%"
if not exist "%DEST%\" (
    echo ERROR: Destination "%DEST%" is not a valid directory.
    goto :usage
)

:: Locate MSBuild
set "MSB=%MSBUILD%"
if defined MSB set "MSB=%MSB:"=%"
if not defined MSB set "MSB=none"
if not exist "%MSB%" (
    set "MSB="
    for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -find MSBuild\**\Bin\MSBuild.exe`) do set "MSB=%%i"
)
if not exist "%MSB%" (
    echo ERROR: MSBuild not found. Set MSBUILD to the full path of MSBuild.exe.
    exit /b 1
)

echo Build %CONFIG% %PROG% and install to "%DEST%"

:: Kill app if running, so the exe can be replaced
taskkill /IM %PROG%.exe /F 2>nul

pushd "%~dp0REDT"

echo ---- Clean %PROG%
if exist obj rmdir /s /q obj
if exist bin rmdir /s /q bin

echo ---- Build %CONFIG% %PROG%
"%MSB%" "%PROG%.sln" -m -p:Configuration="%CONFIG%";Platform="Any CPU" -verbosity:minimal -nologo
if errorlevel 1 (
    echo ERROR: MSBuild failed.
    popd
    exit /b 1
)
if not exist "bin\%CONFIG%\%PROG%.exe" (
    echo ERROR: Failed to build bin\%CONFIG%\%PROG%.exe
    popd
    exit /b 1
)

echo ---- Copy to "%DEST%"
copy /Y "bin\%CONFIG%\%PROG%.exe" "%DEST%\%PROG%.exe"
if errorlevel 1 (
    echo ERROR: Copy failed.
    popd
    exit /b 1
)
popd

:: Play happy tone
rundll32 user32.dll,MessageBeep
exit /b 0

:usage
echo.
echo Usage: build.bat ^<destination-bin-dir^>
echo    or set BINDIR to an existing directory and run build.bat with no arguments.
exit /b 1
