@echo off
rem Build the Windows app and its tests with what Windows itself ships (IoT-minimal baseline: .NET Framework 4.8
rem and its in-box C# 5 compiler with the WPF assemblies). No SDK, no NuGet, no dotnet, no MSBuild project.
rem
rem   build.cmd             developer build (no self-updater) + the tests
rem   build.cmd --release   the self-updater on, the tests, then dist\G80-Apps-Windows.exe
rem   build.cmd --no-test
rem
rem Out: ..\build\windows\G80-Apps-Windows.exe, ..\build\windows\g80tests.exe. The tests read ..\spec and
rem g80-platform beside this repo (or set G80_PLATFORM); the flow test that signs an empty source uses Python
rem when there is one (developer machines and CI) and is skipped otherwise.
setlocal
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
if not exist "%FW%\csc.exe" (
    echo No in-box C# compiler at %FW%: is .NET Framework 4.8 installed?
    exit /b 1
)
cd /d "%~dp0"
set REPO=%~dp0..
set OUT=%REPO%\build\windows
set RELEASE=
set NOTEST=
:args
if "%~1"=="" goto argsdone
if "%~1"=="--release" set RELEASE=1
if "%~1"=="--no-test" set NOTEST=1
shift
goto args
:argsdone
if "%G80_PLATFORM%"=="" set G80_PLATFORM=%REPO%\..\g80-platform

rem One version for every port: g80installer/__init__.py
set VER=
for /f "tokens=2 delims==" %%v in ('findstr /b /c:"__version__" "%REPO%\g80installer\__init__.py"') do set VER=%%v
set VER=%VER: =%
set VER=%VER:"=%
if "%VER%"=="" (
    echo no __version__ in g80installer\__init__.py
    exit /b 1
)
echo G80 Apps for Windows %VER%

if exist "%OUT%" rmdir /s /q "%OUT%"
mkdir "%OUT%\update-test"
call :version "%OUT%\Version.cs" %VER%
call :version "%OUT%\Version999.cs" 9.9.9

set DEFINE=
if "%RELEASE%"=="1" set DEFINE=/define:ENABLE_AUTO_UPDATE
set COMMON=/nologo /langversion:5 /warnaserror+ /optimize+ /platform:anycpu /r:System.Numerics.dll
set APPREFS=/lib:"%FW%\WPF" /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll
set RES=/resource:"%REPO%\spec\texts.json",texts.json /resource:"%REPO%\g80installer\keys\default.pub",default.pub
set APPRES=/resource:Resources\G80Apps.ico,G80Apps.ico
set WIN=/target:winexe /win32manifest:Resources\app.manifest /win32icon:Resources\G80Apps.ico

"%FW%\csc.exe" %COMMON% %APPREFS% %RES% %APPRES% %WIN% %DEFINE% /out:"%OUT%\G80-Apps-Windows.exe" /recurse:src\*.cs "%OUT%\Version.cs"
if errorlevel 1 exit /b 1
echo built %OUT%\G80-Apps-Windows.exe

if "%NOTEST%"=="1" goto dist

rem the same app saying 9.9.9: what the self-updater test downloads from its stand-in GitHub
"%FW%\csc.exe" %COMMON% %APPREFS% %RES% %APPRES% %WIN% %DEFINE% /out:"%OUT%\update-test\G80-Apps-Windows.exe" /recurse:src\*.cs "%OUT%\Version999.cs"
if errorlevel 1 exit /b 1

"%FW%\csc.exe" %COMMON% %RES% /target:exe /out:"%OUT%\g80tests.exe" /recurse:src\Crypto\*.cs /recurse:src\Core\*.cs /recurse:tests\*.cs
if errorlevel 1 exit /b 1
"%OUT%\g80tests.exe" --repo "%REPO%" --platform "%G80_PLATFORM%" --app "%OUT%\G80-Apps-Windows.exe" --update-exe "%OUT%\update-test\G80-Apps-Windows.exe"
if errorlevel 1 exit /b 1

:dist
if not "%RELEASE%"=="1" goto done
if not exist "%REPO%\dist" mkdir "%REPO%\dist"
copy /y "%OUT%\G80-Apps-Windows.exe" "%REPO%\dist\G80-Apps-Windows.exe" >nul
echo release: %REPO%\dist\G80-Apps-Windows.exe
:done
echo BUILD OK
exit /b 0

:version
> "%~1" echo [assembly: System.Reflection.AssemblyVersion("%2.0")]
>> "%~1" echo [assembly: System.Reflection.AssemblyFileVersion("%2.0")]
>> "%~1" echo [assembly: System.Reflection.AssemblyInformationalVersion("%2")]
>> "%~1" echo [assembly: System.Reflection.AssemblyTitle("G80 Apps")]
>> "%~1" echo [assembly: System.Reflection.AssemblyProduct("G80 Apps")]
>> "%~1" echo [assembly: System.Reflection.AssemblyDescription("Puts apps on your Genesis G80's map card")]
>> "%~1" echo [assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
exit /b 0
