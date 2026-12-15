@echo off
setlocal
echo =====================================================================
echo Building AntVenom's Clip Mixer v1.0.2 - Dual Release Publisher
echo =====================================================================
echo.
echo [1/2] Building Lightweight Edition (~200 KB, uses .NET 8 Desktop Runtime)...
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o ./publish/Lightweight
if %ERRORLEVEL% NEQ 0 goto :error

echo.
echo [2/2] Building Compressed Standalone Edition (~65 MB, zero-dependency)...
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o ./publish/Standalone
if %ERRORLEVEL% NEQ 0 goto :error

echo.
echo =====================================================================
echo SUCCESS! Both v1.0.2 Windows executables are ready to distribute:
echo.
echo   1) Lightweight (~200 KB - uses shared .NET 8 Desktop Runtime):
echo      %~dp0publish\Lightweight\AntVenomClipMixer.exe
echo.
echo   2) Standalone (~65 MB compressed - zero installs required):
echo      %~dp0publish\Standalone\AntVenomClipMixer.exe
echo =====================================================================
pause
exit /b 0

:error
echo.
echo Build failed. Make sure the .NET 8 SDK is installed: https://dot.net
pause
exit /b 1
