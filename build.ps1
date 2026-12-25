# Builds GpuCurveLab.exe (C# 5 / .NET Framework 4.x compiler that ships with Windows: no SDK needed).
param([string]$Out)
$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $dir "src"
$outExe = if ($Out) { $Out } else { Join-Path $dir "GpuCurveLab.exe" }
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
# The manifest's version must follow AssemblyInfo's (it stayed at 0.3.2 for three releases).
$ver = [regex]::Match((Get-Content (Join-Path $src "AssemblyInfo.cs") -Raw), 'AssemblyVersion\("([0-9.]+)"\)').Groups[1].Value
if ((Get-Content (Join-Path $src "app.manifest") -Raw) -notmatch ('assemblyIdentity version="' + [regex]::Escape($ver) + '"')) { throw "src\app.manifest version is not $ver (AssemblyInfo.cs): update it" }
$files = Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName }
& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /warnaserror+ /codepage:65001 /win32manifest:"$(Join-Path $src 'app.manifest')" /win32icon:"$(Join-Path $src 'app.ico')" `
    /resource:"$(Join-Path $dir 'fonts\Orbitron.ttf'),GpuLab.Fonts.Orbitron.ttf" /resource:"$(Join-Path $dir 'fonts\Tomorrow-Bold.ttf'),GpuLab.Fonts.Tomorrow-Bold.ttf" `
    /resource:"$(Join-Path $dir 'pawnio\RyzenSMU.bin'),GpuLab.PawnIO.RyzenSMU.bin" /resource:"$(Join-Path $dir 'pawnio\IntelMSR.bin'),GpuLab.PawnIO.IntelMSR.bin" `
    /out:"$outExe" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.Web.Extensions.dll $files
if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
"Built $outExe"
