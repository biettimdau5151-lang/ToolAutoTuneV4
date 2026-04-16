@echo off
setlocal
set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"

call "%ROOT%\AutoTuneAnalyzerService\build_service.cmd"
if errorlevel 1 exit /b 1

dotnet publish "%ROOT%\AutoTuneTool\AutoTuneTool.csproj" -c Release -r win-x64 --self-contained true ^
  /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true ^
  -o "%ROOT%\publish\win-x64"
if errorlevel 1 exit /b 1

copy /Y "%ROOT%\AutoTuneAnalyzerService\build\AutoTuneAnalyzerService.exe" "%ROOT%\publish\win-x64\AutoTuneAnalyzerService.exe" >nul
echo Publish completed: %ROOT%\publish\win-x64
exit /b 0
