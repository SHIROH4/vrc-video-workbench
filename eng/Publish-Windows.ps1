[CmdletBinding()]
param(
    [string] $Version = '0.1.0-preview.0',
    [string] $OutputDirectory = 'artifacts/windows',
    [switch] $SkipInstaller
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$') {
    throw "Version must be a semantic version (for example 1.2.3-preview.1): $Version"
}
$outputPath = [IO.Path]::GetFullPath((Join-Path $repoRoot $OutputDirectory))
if (-not $outputPath.StartsWith("$repoRoot$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) {
    throw "Output directory must stay inside the repository: $outputPath"
}
if (Test-Path -LiteralPath $outputPath) { Remove-Item -LiteralPath $outputPath -Recurse -Force }
$publishPath = Join-Path $outputPath 'publish'
$metadataPath = Join-Path $outputPath 'metadata'
New-Item -ItemType Directory -Path $publishPath, $metadataPath -Force | Out-Null

Push-Location $repoRoot
try {
    & dotnet publish 'src/VrcWorkbench.App/VrcWorkbench.App.csproj' --configuration Release --runtime win-x64 --self-contained true `
        --output $publishPath -p:Version=$Version -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
} finally { Pop-Location }

$appExe = Join-Path $publishPath 'VrcWorkbench.App.exe'
if (-not (Test-Path -LiteralPath $appExe)) { throw "Published apphost not found: $appExe" }

if ($env:WINDOWS_SIGNING_CERT_PATH -and $env:WINDOWS_SIGNING_CERT_PASSWORD -and $env:SIGNTOOL_PATH) {
    & $env:SIGNTOOL_PATH sign /fd SHA256 /tr 'http://timestamp.digicert.com' /td SHA256 /f $env:WINDOWS_SIGNING_CERT_PATH /p $env:WINDOWS_SIGNING_CERT_PASSWORD $appExe
    if ($LASTEXITCODE -ne 0) { throw "Signing the application failed with exit code $LASTEXITCODE" }
    $signingStatus = 'Signed with the configured Windows code-signing certificate.'
} else {
    $signingStatus = 'Unsigned build. Configure WINDOWS_SIGNING_CERT_PFX_BASE64 and WINDOWS_SIGNING_CERT_PASSWORD repository secrets to sign release binaries.'
}
Set-Content -LiteralPath (Join-Path $metadataPath 'SIGNING-STATUS.txt') -Value $signingStatus -Encoding utf8

$env:APP_VERSION = $Version
& (Join-Path $PSScriptRoot 'New-ThirdPartyNotices.ps1') -PublishDirectory $publishPath -OutputDirectory $metadataPath
if ($LASTEXITCODE -ne 0) { throw 'Third-party notice generation failed.' }
Copy-Item (Join-Path $repoRoot 'README.md') $metadataPath
Copy-Item (Join-Path $repoRoot 'LICENSE-DECISION.md') $metadataPath

$currentTag = (& git -C $repoRoot describe --tags --exact-match 2>$null | Select-Object -First 1)
$previousTag = $null
if ($LASTEXITCODE -eq 0 -and $currentTag) {
    $previousTag = & git -C $repoRoot describe --tags --abbrev=0 "$currentTag^" 2>$null
    if ($LASTEXITCODE -ne 0) { $previousTag = $null }
}
$changeRange = if ($previousTag) { "$previousTag..HEAD" } else { 'HEAD~20..HEAD' }
$changeEntries = @(& git -C $repoRoot log --pretty=format:'- %s (%h)' --no-merges $changeRange 2>$null)
if ($LASTEXITCODE -ne 0 -or $changeEntries.Count -eq 0) {
    $changeEntries = @(& git -C $repoRoot log --pretty=format:'- %s (%h)' --no-merges -n 20 HEAD)
}
$changeHeader = if ($previousTag) { "Changes since $previousTag" } else { "Changes in $Version" }
Set-Content -LiteralPath (Join-Path $metadataPath 'CHANGELOG-RELEASE.md') -Value (@("# $changeHeader", '') + $changeEntries) -Encoding utf8

& $appExe --package-smoke-test
if ($LASTEXITCODE -ne 0) { throw 'Published portable app failed its package smoke test.' }

$portableRoot = Join-Path $outputPath 'portable'
New-Item -ItemType Directory -Path $portableRoot -Force | Out-Null
$portableApp = Join-Path $portableRoot 'VrcVideoWorkbench'
New-Item -ItemType Directory -Path $portableApp -Force | Out-Null
Copy-Item (Join-Path $publishPath '*') $portableApp -Recurse -Force
Copy-Item (Join-Path $metadataPath '*') $portableApp -Recurse -Force
$zipPath = Join-Path $outputPath "VrcVideoWorkbench-$Version-win-x64-portable.zip"
Compress-Archive -Path $portableApp -DestinationPath $zipPath -CompressionLevel Optimal

$verifyPath = Join-Path $outputPath 'portable-verify'
Expand-Archive -LiteralPath $zipPath -DestinationPath $verifyPath -Force
$portableExe = Join-Path $verifyPath 'VrcVideoWorkbench/VrcWorkbench.App.exe'
& $portableExe --package-smoke-test
if ($LASTEXITCODE -ne 0) { throw 'Extracted portable ZIP failed its package smoke test.' }

if (-not $SkipInstaller) {
    $compiler = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if (-not $compiler) { throw 'Inno Setup ISCC.exe is required. Install Inno Setup 6 or pass -SkipInstaller.' }
    $installerPath = Join-Path $outputPath "VrcVideoWorkbench-$Version-win-x64-setup.exe"
    & $compiler.Source (Join-Path $PSScriptRoot 'VrcVideoWorkbench.iss') "/DAppVersion=$Version" "/DPublishDir=$publishPath" "/DMetadataDir=$metadataPath" "/O$outputPath" "/F$(Split-Path $installerPath -LeafBase)"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $installerPath)) { throw 'Inno Setup compilation failed.' }
    if ($env:WINDOWS_SIGNING_CERT_PATH -and $env:WINDOWS_SIGNING_CERT_PASSWORD -and $env:SIGNTOOL_PATH) {
        & $env:SIGNTOOL_PATH sign /fd SHA256 /tr 'http://timestamp.digicert.com' /td SHA256 /f $env:WINDOWS_SIGNING_CERT_PATH /p $env:WINDOWS_SIGNING_CERT_PASSWORD $installerPath
        if ($LASTEXITCODE -ne 0) { throw "Signing the installer failed with exit code $LASTEXITCODE" }
    }
}

$hashFiles = @(Get-ChildItem -LiteralPath $outputPath -File; Get-ChildItem -LiteralPath $metadataPath -File -Recurse)
$hashLines = foreach ($file in $hashFiles) {
    $relativePath = [IO.Path]::GetRelativePath($outputPath, $file.FullName).Replace([IO.Path]::DirectorySeparatorChar, '/')
    "$(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256 | Select-Object -ExpandProperty Hash)  $relativePath"
}
Set-Content -LiteralPath (Join-Path $outputPath 'SHA256SUMS.txt') -Value $hashLines -Encoding ascii
Write-Host "Windows package created under $outputPath"
