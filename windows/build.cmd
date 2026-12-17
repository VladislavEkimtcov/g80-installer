@echo off
rem Build the Windows installer and its tests with what Windows itself ships (IoT-minimal baseline:
rem .NET Framework 4.8, the in-box C# 5 compiler and MSBuild). No SDK, no NuGet, no dotnet.
rem   build.cmd            build + run the tests (g80-platform next to this repo, or set G80_PLATFORM)
setlocal
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
cd /d "%~dp0"
if not exist build mkdir build
if "%G80_PLATFORM%"=="" set G80_PLATFORM=%~dp0..\..\g80-platform

"%FW%\csc.exe" /nologo /langversion:5 /warnaserror+ /target:exe /out:build\g80tests.exe ^
    /r:System.Numerics.dll /recurse:src\Crypto\*.cs /recurse:tests\*.cs
if errorlevel 1 exit /b 1
build\g80tests.exe "%G80_PLATFORM%"
if errorlevel 1 exit /b 1
echo BUILD OK
