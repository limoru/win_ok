# 离线构建脚本：所有 NuGet 包已在 .\offline-nuget 内，NuGet.Config 已把源指向它。
# 要求：机器上已安装 .NET SDK 9.0.315（global.json 固定版本，rollForward=disable）。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $root
try {
    dotnet restore AutomationPlatform.slnx --force
    if ($LASTEXITCODE -ne 0) { throw "restore failed" }
    dotnet build AutomationPlatform.slnx --no-restore -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "build failed" }
} finally {
    Pop-Location
}
