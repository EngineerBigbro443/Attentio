@echo off
REM Builds Attentio in Release and packages it into a single installer.
REM Needs Inno Setup 6 installed (https://jrsoftware.org/isdl.php).

setlocal
set ISCC="%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not exist %ISCC% (
  echo Inno Setup 6 not found at %ISCC%
  echo Install it from https://jrsoftware.org/isdl.php and run this again.
  exit /b 1
)

where msbuild >nul 2>&1
if errorlevel 1 (
  echo msbuild is not on PATH.
  echo Run this from "Developer Command Prompt for VS", or just build
  echo Release^|x64 in Visual Studio and run ISCC on Attentio.iss yourself.
  exit /b 1
)

echo Building Attentio ^(Release, x64^)...
msbuild "%~dp0..\AttentioBot\Attentio.csproj" /p:Configuration=Release /p:Platform=x64 /v:minimal
if errorlevel 1 (
  echo Build failed - installer not built.
  exit /b 1
)

echo Packaging...
%ISCC% /DSourceDir="..\AttentioBot\bin\x64\Release\net48" "%~dp0Attentio.iss"
if errorlevel 1 exit /b 1

echo.
echo Done. See installer\Output\
endlocal
