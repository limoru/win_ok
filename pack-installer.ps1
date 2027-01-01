<#
Builds the Windows installer for Kes Automation.

    .\pack-installer.ps1            # includes the current user's configs as first-run seeds
    .\pack-installer.ps1 -NoConfigs # do not include any config files

Output: .artifacts\installer\KesAutomation-Setup-<version>.exe

The payload is a self-contained win-x64 publish (so the target machine does not
need .NET installed), with models\ppocrv5 included and the OpenVINO GPU/NPU
plugins and non-Chinese satellite resources removed.
#>
#requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$NoConfigs
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot
if (-not $root) { $root = Split-Path -Parent $MyInvocation.MyCommand.Path }

function Find-Iscc {
    param([string]$Root)

    if ($env:KES_ISCC -and (Test-Path $env:KES_ISCC)) { return $env:KES_ISCC }
    $candidates = @(
        (Join-Path $Root '.artifacts\tools\inno\pkg\tools\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 7\ISCC.exe',
        'C:\Program Files\Inno Setup 7\ISCC.exe'
    )
    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) { return $candidate }
    }
    return $null
}

Push-Location $root
try {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) { throw 'dotnet was not found. Install the .NET 9 SDK first.' }

    $payload = Join-Path $root '.artifacts\release'
    if (Test-Path $payload) { Remove-Item $payload -Recurse -Force }

    # The apphost is generated incrementally. Delete the cached intermediate so
    # that UseAppHost and CetCompat from Kes.Gui.csproj really take effect.
    $apphostIntermediate = Join-Path $root 'Kes.Gui\obj\Release\net9.0-windows10.0.19041.0\win-x64\apphost.exe'
    if (Test-Path $apphostIntermediate) { Remove-Item $apphostIntermediate -Force }

    Write-Host '[1/5] dotnet publish (self-contained win-x64) ...'
    & dotnet publish (Join-Path $root 'Kes.Gui\Kes.Gui.csproj') `
        -c Release -r win-x64 --self-contained true `
        -p:UseAppHost=true -p:CetCompat=false `
        -o $payload --source 'https://api.nuget.org/v3/index.json' -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
    if (-not (Test-Path (Join-Path $payload 'Kes.Gui.exe'))) { throw 'Kes.Gui.exe was not produced.' }
    if (-not (Test-Path (Join-Path $payload 'Assets\ChaosFeatures'))) { throw 'Assets\ChaosFeatures is missing from the publish output.' }

    $modelsSource = Join-Path $root 'models\ppocrv5'
    foreach ($relative in @('det\det.onnx', 'rec\rec.onnx', 'ppocrv5_dict.txt')) {
        if (-not (Test-Path (Join-Path $modelsSource $relative))) {
            throw "PP-OCRv5 model file not found: models\ppocrv5\$relative"
        }
    }
    $modelsDest = Join-Path $payload 'models'
    New-Item -ItemType Directory -Path $modelsDest -Force | Out-Null
    Copy-Item $modelsSource (Join-Path $modelsDest 'ppocrv5') -Recurse -Force

    Write-Host '[2/5] trim payload ...'
    Remove-Item (Join-Path $payload 'logs') -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $payload 'cache.json') -Force -ErrorAction SilentlyContinue
    Get-ChildItem $payload -File |
        Where-Object { $_.Name -match '_(gpu|npu)_' } |
        ForEach-Object { Remove-Item $_.FullName -Force }
    Get-ChildItem $payload -Directory |
        Where-Object { $_.Name -match '^[a-z]{2}(-[A-Za-z]+)?$' -and $_.Name -ne 'zh-Hans' } |
        ForEach-Object { Remove-Item $_.FullName -Recurse -Force }

    foreach ($required in @(
        'Kes.Gui.exe', 'Kes.Gui.dll', 'Kes.Gui.runtimeconfig.json',
        'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'clrjit.dll',
        'onnxruntime.dll', 'OpenCvSharpExtern.dll', 'PresentationFramework.dll',
        'models\ppocrv5\det\det.onnx', 'models\ppocrv5\rec\rec.onnx', 'models\ppocrv5\ppocrv5_dict.txt',
        'Assets\ChaosFeatures'
    )) {
        if (-not (Test-Path (Join-Path $payload $required))) {
            throw "Payload is missing required item: $required"
        }
    }

    Write-Host '[3/5] prepare config seeds ...'
    $seed = Join-Path $root '.artifacts\seed-configs'
    if (Test-Path $seed) { Remove-Item $seed -Recurse -Force }
    New-Item -ItemType Directory -Path $seed -Force | Out-Null
    if (-not $NoConfigs) {
        $configDir = Join-Path $env:LOCALAPPDATA 'KesAutomation\configs'
        if (Test-Path $configDir) {
            foreach ($name in @('task-profiles.json', 'app-preferences.json', 'session-selections.json')) {
                $source = Join-Path $configDir $name
                if (Test-Path $source) { Copy-Item $source (Join-Path $seed $name) -Force }
            }
        }
        $seeded = @(Get-ChildItem $seed -File -Filter '*.json').Count
        if ($seeded -eq 0) {
            Write-Warning "No config files found under $configDir; the installer will not seed any settings."
        } else {
            Write-Host "  seeded $seeded config file(s) from $configDir"
        }
    } else {
        Write-Host '  -NoConfigs: skipping config seeds'
    }

    Write-Host '[4/5] locate Inno Setup compiler ...'
    $iscc = Find-Iscc -Root $root
    if (-not $iscc) {
        Write-Host '  downloading Tools.InnoSetup 7.1.1 from NuGet ...'
        $toolsDir = Join-Path $root '.artifacts\tools\inno'
        New-Item -ItemType Directory -Path $toolsDir -Force | Out-Null
        $nupkg = Join-Path $toolsDir 'tools.innosetup.7.1.1.nupkg'
        $zip = Join-Path $toolsDir 'tools.innosetup.7.1.1.zip'
        $pkgDir = Join-Path $toolsDir 'pkg'
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/7.1.1/tools.innosetup.7.1.1.nupkg' -OutFile $nupkg -UseBasicParsing
        Copy-Item $nupkg $zip -Force
        if (Test-Path $pkgDir) { Remove-Item $pkgDir -Recurse -Force }
        Expand-Archive -Path $zip -DestinationPath $pkgDir -Force
        $iscc = Find-Iscc -Root $root
    }
    if (-not $iscc) { throw 'ISCC.exe (Inno Setup 7) was not found. Install Inno Setup 7 or set KES_ISCC.' }
    Write-Host "  using $iscc"

    Write-Host '[5/5] compile installer ...'
    $installerDir = Join-Path $root '.artifacts\installer'
    if (Test-Path $installerDir) {
        # Remove the previous setup first: a Low integrity compiler cannot
        # overwrite a setup whose integrity label was raised to Medium.
        Get-ChildItem $installerDir -File -Filter 'KesAutomation-Setup-*.exe' |
            ForEach-Object { Remove-Item $_.FullName -Force }
    }
    & $iscc '/Qp' (Join-Path $root 'installer\KesAutomation.iss')
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

    $setup = Get-ChildItem $installerDir -File -Filter 'KesAutomation-Setup-*.exe' |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    if (-not $setup) { throw 'The installer executable was not produced.' }

    # Sandboxed build environments can label workspace files with Low integrity.
    # A setup launched with a Low integrity token cannot write to %TEMP%, the
    # Start Menu, or HKCU, so make sure the delivered installer is Medium.
    $icacls = Join-Path $env:SystemRoot 'System32\icacls.exe'
    if (Test-Path $icacls) {
        & $icacls $setup.FullName '/setintegritylevel' 'Medium' *> $null
        if ($LASTEXITCODE -ne 0) {
            Write-Warning 'Could not set the installer integrity level to Medium. If the build workspace is Low integrity, move the setup to a normal folder before running it.'
        }
    }

    Write-Host ''
    Write-Host ("Installer: {0}" -f $setup.FullName)
    Write-Host ("Size:      {0:N1} MB" -f ($setup.Length / 1MB))
}
finally {
    Pop-Location
}
