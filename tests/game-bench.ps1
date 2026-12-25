# Builds the game scene as a program of its own next to this folder's temp files and runs it: game-bench.ps1 [-Arguments "--stress --seconds 60 --window"]
param([string]$Arguments = "", [string]$Out = (Join-Path $env:TEMP "GameBench.exe"), [switch]$NoRun)
$ErrorActionPreference = "Stop"; $dir = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$files = @(Get-ChildItem (Join-Path $dir "src") -Filter *.cs | ForEach-Object { $_.FullName }) + (Join-Path $dir "tests\GameBench.cs")
& (Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe") /nologo /target:exe /main:GpuLab.GameBench /platform:x64 /optimize+ /warn:4 /warnaserror+ /codepage:65001 /win32manifest:"$(Join-Path $dir 'src\app.manifest')" /out:"$Out" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Management.dll $files
if ($LASTEXITCODE -ne 0) { throw "Compilation failed" }
if (-not $NoRun) { & $Out @($Arguments.Split(" ") | Where-Object { $_ }) }
