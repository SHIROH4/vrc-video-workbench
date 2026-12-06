[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $InstallerPath
)

$ErrorActionPreference = 'Stop'
$installer = (Resolve-Path -LiteralPath $InstallerPath).Path
$sandbox = Join-Path $env:TEMP "VrcWorkbenchInstallerTest-$([guid]::NewGuid().ToString('N'))"
$installDirectory = Join-Path $sandbox 'installed-app'
$appData = Join-Path $env:LOCALAPPDATA 'VrcVideoWorkbench'
$marker = Join-Path $appData "installer-test-$([guid]::NewGuid().ToString('N')).txt"
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
New-Item -ItemType Directory -Path $appData -Force | Out-Null
Set-Content -LiteralPath $marker -Value 'user data must survive installer operations'

try {
    foreach ($operation in 'install', 'reinstall') {
        $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=$installDirectory")
        $process = Start-Process -FilePath $installer -ArgumentList $arguments -Wait -PassThru
        if ($process.ExitCode -ne 0) { throw "Installer $operation failed with exit code $($process.ExitCode)." }
        $app = Join-Path $installDirectory 'VrcWorkbench.App.exe'
        if (-not (Test-Path -LiteralPath $app)) { throw "Installed application was not found at $app" }
        & $app --package-smoke-test
        if ($LASTEXITCODE -ne 0) { throw "Installed application failed smoke test after $operation." }
        if (-not (Test-Path -LiteralPath $marker)) { throw "User data marker disappeared after $operation." }
    }

    $uninstaller = Join-Path $installDirectory 'unins000.exe'
    if (-not (Test-Path -LiteralPath $uninstaller)) { throw 'Inno Setup uninstaller was not installed.' }
    $process = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Uninstall failed with exit code $($process.ExitCode)." }
    if (Test-Path -LiteralPath $installDirectory) { throw 'Application directory remained after uninstall.' }
    if (-not (Test-Path -LiteralPath $marker)) { throw 'Uninstall removed user data.' }
    Write-Host 'Install, same-version reinstall, uninstall, and user-data preservation checks passed.'
} finally {
    Remove-Item -LiteralPath $marker -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
}
