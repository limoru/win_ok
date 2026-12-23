# 无需管理员：把便携版 .NET SDK 解压到当前用户目录并设置用户级环境变量。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$zip = Join-Path $root 'offline-sdk\dotnet-sdk-9.0.315-win-x64.zip'
$target = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
if (-not (Test-Path $zip)) { throw "missing $zip" }
New-Item -ItemType Directory -Force -Path $target | Out-Null
Write-Host "解压 SDK 到 $target ..."
Expand-Archive -Path $zip -DestinationPath $target -Force
if (-not (Test-Path (Join-Path $target 'dotnet.exe'))) { throw "解压后找不到 dotnet.exe" }
$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if ($null -eq $userPath) { $userPath = '' }
if ($userPath -notlike "*$target*") {
    [Environment]::SetEnvironmentVariable('Path', "$target;$userPath", 'User')
}
[Environment]::SetEnvironmentVariable('DOTNET_ROOT', $target, 'User')
Write-Host "已写入用户环境变量: DOTNET_ROOT=$target, PATH 前置该目录"
Write-Host "打开新的终端后执行 dotnet --list-sdks 验证"
