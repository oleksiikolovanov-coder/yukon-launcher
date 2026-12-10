@echo off
setlocal
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe

if not exist "%CSC%" (
    echo [ERROR] C# compiler not found at %CSC%
    exit /b 1
)

echo [1/2] Building YukonRPLauncher.exe...
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /utf8output ^
  /win32icon:launcher.ico ^
  /resource:assets\png\ui_btn_play_running.png,ui_btn_play_running.png ^
  /resource:assets\png\ui_side_miami_active.png,ui_side_miami_active.png ^
  /resource:assets\png\ui_side_miami_hover.png,ui_side_miami_hover.png ^
  /resource:assets\png\ui_side_miami_idle.png,ui_side_miami_idle.png ^
  /out:YukonRPLauncher.exe ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
  src\Program.cs src\LauncherForm.cs src\MtaServerQuery.cs src\UpdaterEngine.cs src\DiagnosticReporter.cs src\GameDiagnosticsMonitor.cs

if errorlevel 1 (
    echo [ERROR] Launcher build failed!
    exit /b 1
)

echo [2/2] Building Inno Setup Wizard Installer (YukonRPLauncher_Setup.exe)...
set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" set "ISCC=C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if not exist "%ISCC%" set "ISCC=C:\Program Files\Inno Setup 6\ISCC.exe"

if not exist "%ISCC%" (
    echo [ERROR] Inno Setup 6 ISCC.exe not found!
    exit /b 1
)

"%ISCC%" /Q installer\YukonRPLauncher.iss
if errorlevel 1 (
    echo [ERROR] Inno Setup build failed!
    exit /b 1
)

copy /Y dist\YukonRPLauncher_Setup.exe YukonRPLauncher_Setup.exe >NUL
echo [OK] Built YukonRPLauncher.exe and Inno Setup YukonRPLauncher_Setup.exe!
