@echo off
setlocal
set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"

call "C:\BuildTools\Common7\Tools\VsDevCmd.bat" -arch=x64
if errorlevel 1 (
  echo Failed to load VS Build Tools environment.
  exit /b 1
)

"C:\Program Files\CMake\bin\cmake.exe" -S "%ROOT%" -B "%ROOT%\build" -G "NMake Makefiles" -DCMAKE_BUILD_TYPE=Release
if errorlevel 1 exit /b 1

"C:\Program Files\CMake\bin\cmake.exe" --build "%ROOT%\build"
if errorlevel 1 exit /b 1

echo Build completed: %ROOT%\build\AutoTuneAnalyzerService.exe
exit /b 0
