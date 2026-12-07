@echo off
setlocal
cd /d "%~dp0.."
dotnet publish MCT112REC.sln -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o BIN
if errorlevel 1 (
  echo ERROR: Fallo la compilacion.
  exit /b 1
)
echo Compilacion completada en BIN\MCT112REC.exe
