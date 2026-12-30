@echo off
setlocal

echo Publishing LinkDesk (self-contained, single-file, win-x64)...
dotnet publish "%~dp0LinkDesk\LinkDesk.csproj" ^
    -c Release ^
    -r win-x64 ^
    --self-contained true ^
    -p:PublishSingleFile=true ^
    -p:IncludeNativeLibrariesForSelfExtract=true ^
    -p:EnableCompressionInSingleFile=true ^
    -p:DebugType=none ^
    -p:DebugSymbols=false ^
    -o "%~dp0Release-Build"

if %ERRORLEVEL% NEQ 0 (
    echo.
    echo Build failed! Make sure the .NET 8 SDK is installed.
    pause
    exit /b %ERRORLEVEL%
)

echo.
echo Build succeeded! Single executable created at:
echo   %~dp0Release-Build\LinkDesk.exe
pause
