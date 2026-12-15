# Builds GpuCurveLab.exe (C# 5 / .NET Framework 4.x compiler that ships with Windows: no SDK needed).
param([string]$Out)
$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $dir "src"
$outExe = if ($Out) { $Out } else { Join-Path $dir "GpuCurveLab.exe" }
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$files = Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName }
& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /warnaserror+ /codepage:65001 /win32manifest:"$(Join-Path $src 'app.manifest')" `
    /out:"$outExe" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll $files
if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
"Built $outExe"
