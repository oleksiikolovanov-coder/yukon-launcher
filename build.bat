@echo off
setlocal
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe

if not exist "%CSC%" (
    echo [ERROR] C# compiler not found at %CSC%
    exit /b 1
)

echo [1/3] Building YukonRPLauncher.exe...
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /utf8output ^
  /win32icon:launcher.ico ^
  /out:YukonRPLauncher.exe ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll ^
  src\Program.cs src\LauncherForm.cs src\MtaServerQuery.cs src\UpdaterEngine.cs

if errorlevel 1 (
    echo [ERROR] Launcher build failed!
    exit /b 1
)

echo [2/3] Packing launcher_payload.zip for installer...
if not exist dist mkdir dist
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference='Stop'; $tmp='dist\_stage'; if(Test-Path $tmp){Remove-Item $tmp -Recurse -Force}; New-Item -ItemType Directory -Force $tmp | Out-Null; Copy-Item 'YukonRPLauncher.exe','servers.json','version.json','launcher.ico' $tmp; Copy-Item 'assets' (Join-Path $tmp 'assets') -Recurse; if(Test-Path 'dist\launcher_payload.zip'){Remove-Item 'dist\launcher_payload.zip' -Force}; Add-Type -AssemblyName System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path $tmp).Path, (Join-Path (Resolve-Path 'dist').Path 'launcher_payload.zip'), [System.IO.Compression.CompressionLevel]::Optimal, $false); Remove-Item $tmp -Recurse -Force"

if errorlevel 1 (
    echo [ERROR] Failed to pack launcher_payload.zip!
    exit /b 1
)

echo [3/3] Building dist\YukonRPLauncher_Setup.exe...
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /utf8output ^
  /win32icon:launcher.ico ^
  /resource:dist\launcher_payload.zip,launcher_payload.zip ^
  /out:dist\YukonRPLauncher_Setup.exe ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:Microsoft.CSharp.dll ^
  installer\SetupProgram.cs

if errorlevel 1 (
    echo [ERROR] Installer build failed!
    exit /b 1
)

del /q dist\launcher_payload.zip 2>NUL
echo [OK] Built YukonRPLauncher.exe and dist\YukonRPLauncher_Setup.exe!
