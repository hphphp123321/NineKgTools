# 在一块真实的 FAT32 或 exFAT 上改名、换名字，看标识、打开前的核对和记录对不对。
# 只在 GitHub 的 Windows 机器上用：会新建并挂上一个虚拟磁盘，那台机器用完就没有了。
param([Parameter(Mandatory)] [ValidateSet('FAT32', 'exFAT')] [string] $FileSystem)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:QUALIFICATION_RUNNER -ne 'github-hosted') { throw 'GitHub-hosted runner only' }

$commands = Join-Path $env:RUNNER_TEMP 'disk.txt'
$disk = Join-Path $env:RUNNER_TEMP "$FileSystem.vhdx"
Set-Content $commands @"
create vdisk file="$disk" maximum=2048 type=expandable
select vdisk file="$disk"
attach vdisk
create partition primary
format fs=$FileSystem quick label=NINEKG
assign letter=T
"@
diskpart /s $commands
if ($LASTEXITCODE -ne 0) { throw "diskpart: $LASTEXITCODE" }
$volume = Get-Volume -DriveLetter T
if ($volume.FileSystem -ne $FileSystem) { throw "T: is $($volume.FileSystem)" }

New-Item T:\tmp -ItemType Directory | Out-Null
$env:TMP = 'T:\tmp'
$env:TEMP = 'T:\tmp'
dotnet test NineKgTools.Tests -c Release --no-build --logger 'console;verbosity=detailed' `
    --filter 'FullyQualifiedName~FileIdentityTests|FullyQualifiedName~SwappedWorkTests|FullyQualifiedName~FileOwnerTests|FullyQualifiedName~UnnoticedRenameTests'
exit $LASTEXITCODE
