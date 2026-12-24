@echo off
chcp 65001 >nul
cd /d "%~dp0"
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe
set RES=
if exist "eos\EOSSDK-Win64-Shipping.dll" set RES=/resource:eos\EOSSDK-Win64-Shipping.dll,PlayLink.EOSSDK.dll
if exist "wintun\wintun.dll" set RES=%RES% /resource:wintun\wintun.dll,PlayLink.wintun.dll
if exist "third_party\openp2p\openp2p.exe" set RES=%RES% /resource:third_party\openp2p\openp2p.exe,PlayLink.openp2p.exe
if exist "third_party\fastp2p\fastp2p.exe" set RES=%RES% /resource:third_party\fastp2p\fastp2p.exe,PlayLink.fastp2p.exe
if exist "third_party\easytier\easytier.zip" set RES=%RES% /resource:third_party\easytier\easytier.zip,PlayLink.easytier.zip
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu %RES% /win32icon:assets\playlink.ico /out:PlayLink.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll ^
  src\*.cs
if errorlevel 1 (
  echo 编译失败
  pause
  exit /b 1
)
echo 编译成功: %~dp0PlayLink.exe
if "%RES%"=="" echo 提示: 未找到 eos\EOSSDK-Win64-Shipping.dll，exe 内未内置 Epic 运行库（可用 exe 同目录的 EOSSDK-Win64-Shipping.dll 替代）