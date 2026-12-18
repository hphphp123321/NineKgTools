<#
.SYNOPSIS
打 NineKgTools Windows x64 便携版（self-contained, ReadyToRun, multi-file）。

.DESCRIPTION
Windows 本地开发者用这个脚本打便携包；CI（Linux runner）走 build-windows.sh。
两边产物完全等价。

输出：
  publish\NineKgTools-win-x64\      解压目录（双击 NineKgTools.Web.exe 启动）
  publish\NineKgTools-win-x64.zip   -Zip 时打包

.PARAMETER Zip
打完 publish 后压成 zip。

.PARAMETER NoR2R
关掉 ReadyToRun 编译——构建快但启动会变慢。一般不要加。

.EXAMPLE
.\scripts\publish\build-windows.ps1
.\scripts\publish\build-windows.ps1 -Zip
#>
[CmdletBinding()]
param(
    [switch]$Zip,
    [switch]$NoR2R
)

$ErrorActionPreference = 'Stop'

# 切到项目根（脚本在 scripts/publish/ 下）
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Root = (Resolve-Path (Join-Path $ScriptDir '..\..')).Path
Set-Location $Root

$OutputDir = Join-Path 'publish' 'NineKgTools-win-x64'
$ZipPath = Join-Path 'publish' 'NineKgTools-win-x64.zip'

New-Item -ItemType Directory -Force -Path 'publish' | Out-Null
# 发布目录可能已有用户配置和数据库，仅允许新建。
New-Item -ItemType Directory -Path $OutputDir -ErrorAction Stop | Out-Null

$r2rNote = if ($NoR2R) { '' } else { ', ReadyToRun' }
Write-Host ">> dotnet publish (win-x64, self-contained$r2rNote, multi-file)"

$publishArgs = @(
    'publish'
    'NineKgTools.Web\NineKgTools.Web.csproj'
    '-c', 'Release'
    '-r', 'win-x64'
    '--self-contained', 'true'
    '-p:PublishSingleFile=false'
    '-o', $OutputDir
)
if (-not $NoR2R) { $publishArgs += '-p:PublishReadyToRun=true' }
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 (exit $LASTEXITCODE)" }

Copy-Item 'LICENSE' $OutputDir
Copy-Item 'README.md' $OutputDir

if ($Zip) {
    Write-Host '>> 打 zip'
    $tempZip = Join-Path 'publish' 'NineKgTools-win-x64.tmp.zip'
    Compress-Archive -Path $OutputDir -DestinationPath $tempZip -CompressionLevel Optimal -Force
    Move-Item -Path $tempZip -Destination $ZipPath -Force
    $size = '{0:N1} MB' -f ((Get-Item $ZipPath).Length / 1MB)
    Write-Host ">> 完成：$ZipPath ($size)"
}
else {
    Write-Host ">> 完成：$OutputDir"
}
