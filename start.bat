@echo off
rem Starts the Licenta application (double-click this file).
rem
rem The application is built first, so it always runs the code that is in this folder; when
rem nothing changed the build takes a few seconds. It is built as Release, into its own output
rem folder, apart from the Debug output used for development and for UI checks.
rem
rem The database is not touched here. After a step that adds a migration: .\db\setup.ps1
setlocal
cd /d "%~dp0"

set "PROJECT=Licenta\Licenta.csproj"
set "EXE=Licenta\bin\Release\net10.0-windows\Licenta.exe"

rem A running copy keeps its files locked, so a build would fail. Start the executable anyway:
rem the application itself tells the user that it is already running.
tasklist /FI "IMAGENAME eq Licenta.exe" /NH 2>nul | find /I "Licenta.exe" >nul
if not errorlevel 1 goto launch

where dotnet >nul 2>&1
if errorlevel 1 goto nosdk

echo Building the application...
dotnet build "%PROJECT%" -c Release --nologo -v quiet
if errorlevel 1 goto buildfailed

:launch
if not exist "%EXE%" goto missing
start "" "%EXE%"
exit /b 0

:nosdk
rem Without the SDK an application that was built earlier can still be started.
if exist "%EXE%" goto launch
echo.
echo The .NET 10 SDK was not found. Install it, then run this file again.
goto failed

:buildfailed
echo.
echo The build failed. The application was not started.
goto failed

:missing
echo.
echo The application was not found: %EXE%
goto failed

:failed
echo.
pause
exit /b 1
