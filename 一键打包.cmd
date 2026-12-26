@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
pushd "%~dp0" || exit /b 1
set "METER_BUILD=%~f0"
powershell.exe -NoLogo -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference='Stop'; try {" ^
  "$src=[IO.Path]::GetDirectoryName($env:METER_BUILD); Set-Location -LiteralPath $src; $dist=Join-Path $src 'dist';" ^
  "$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe';" ^
  "if(!(Test-Path -LiteralPath $csc)){$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'};" ^
  "if(!(Test-Path -LiteralPath $csc)){throw '未找到 .NET Framework 编译器，请安装 .NET Framework 4.8。'};" ^
  "$tmp=Join-Path $dist ([Guid]::NewGuid().ToString('N')); [void][IO.Directory]::CreateDirectory($tmp);" ^
  "try { $app=Join-Path $tmp 'CodexMeter.exe'; $zip=Join-Path $tmp 'CodexMeter.zip';" ^
  "& $csc /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 /r:System.Web.Extensions.dll /win32icon:CodexMeter.ico ('/out:'+$app) CodexMeter.cs;" ^
  "if($LASTEXITCODE -ne 0){throw '编译失败，请按上面的行号修正源码。'};" ^
  "Add-Type -AssemblyName System.IO.Compression.FileSystem;" ^
  "$z=[IO.Compression.ZipFile]::Open($zip,'Create'); try {" ^
  "foreach($p in @($app,'CodexMeter.cs','CodexMeter.ico','readme.md','LICENSE','docs/images/panel.png','docs/images/panel-dark.png','docs/images/ball.gif',$env:METER_BUILD)){" ^
  "$file=Get-Item -LiteralPath $p; $name=if($p.StartsWith('docs/')){$p}else{$file.Name};" ^
  "[void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z,$file.FullName,('CodexMeter/'+$name))" ^
  "}}finally{$z.Dispose()};" ^
  "Copy-Item -LiteralPath $app,$zip -Destination $dist -Force; Write-Host ('打包成功，文件位于 '+$dist) -ForegroundColor Green" ^
  "}finally{foreach($n in 'CodexMeter.exe','CodexMeter.zip'){[IO.File]::Delete((Join-Path $tmp $n))}; [IO.Directory]::Delete($tmp)}" ^
  "}catch{Write-Host $_.Exception.Message -ForegroundColor Red; exit 1}"
set "rc=%errorlevel%"
popd
if /i not "%~1"=="--no-pause" pause
exit /b %rc%