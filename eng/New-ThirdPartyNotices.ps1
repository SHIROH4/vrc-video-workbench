[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PublishDirectory,

    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$publishPath = (Resolve-Path -LiteralPath $PublishDirectory).Path
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$outputPath = (Resolve-Path -LiteralPath $OutputDirectory).Path
$depsFile = Get-ChildItem -LiteralPath $publishPath -Filter '*.deps.json' | Select-Object -First 1
if (-not $depsFile) { throw "No deps.json found in $publishPath" }

$deps = Get-Content -LiteralPath $depsFile.FullName -Raw | ConvertFrom-Json
$packageKeys = @($deps.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' } | ForEach-Object Name | Sort-Object -Unique)
$nugetRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$components = [System.Collections.Generic.List[object]]::new()
$noticeLines = [System.Collections.Generic.List[string]]::new()
$noticeLines.Add('VRC Video Workbench third-party notices')
$noticeLines.Add('This inventory covers NuGet packages present in the published application dependency manifest.')
$noticeLines.Add('')
$licenseRoot = Join-Path $outputPath 'licenses'
New-Item -ItemType Directory -Path $licenseRoot -Force | Out-Null

foreach ($key in $packageKeys) {
    $id, $version = $key.Split('/', 2)
    $packageDirectory = Join-Path (Join-Path $nugetRoot $id.ToLowerInvariant()) $version.ToLowerInvariant()
    $nuspec = Get-ChildItem -LiteralPath $packageDirectory -Filter '*.nuspec' -ErrorAction SilentlyContinue | Select-Object -First 1
    $licenseNode = $null
    if ($nuspec) {
        [xml]$xml = Get-Content -LiteralPath $nuspec.FullName -Raw
        $licenseNode = $xml.SelectSingleNode("//*[local-name()='license']")
    }

    $licenseExpression = $null
    $licenseFile = $null
    if ($licenseNode) {
        if ($licenseNode.GetAttribute('type') -eq 'file') {
            $relativeLicensePath = $licenseNode.InnerText.Trim()
            if ($relativeLicensePath) {
                $resolvedLicensePath = [IO.Path]::GetFullPath((Join-Path $packageDirectory $relativeLicensePath))
                $packagePrefix = $packageDirectory.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
                if ($resolvedLicensePath.StartsWith($packagePrefix, [StringComparison]::OrdinalIgnoreCase)) {
                    $licenseFile = $resolvedLicensePath
                }
            }
        } else {
            $licenseExpression = $licenseNode.InnerText.Trim()
        }
    }

    if (-not $licenseFile -or -not (Test-Path -LiteralPath $licenseFile)) {
        $licenseFile = Get-ChildItem -LiteralPath $packageDirectory -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^(LICENSE|LICENCE|COPYING|NOTICE)(\.|$)' } |
            Select-Object -First 1 -ExpandProperty FullName
    }

    $componentLicense = if ($licenseExpression) {
        @{ expression = $licenseExpression }
    } elseif ($licenseFile) {
        @{ license = @{ name = "See licenses/$id/$version/$([IO.Path]::GetFileName($licenseFile))" } }
    } else {
        @{ license = @{ name = 'NOASSERTION - manual license review required' } }
    }

    $components.Add(@{
        type = 'library'
        name = $id
        version = $version
        purl = "pkg:nuget/$id@$version"
        licenses = @($componentLicense)
    })

    $noticeLines.Add("- $id $version — $(if ($licenseExpression) { $licenseExpression } elseif ($licenseFile) { 'license text included' } else { 'license needs manual review' })")
    if ($licenseFile) {
        $destinationDirectory = Join-Path $licenseRoot (Join-Path $id $version)
        New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
        Copy-Item -LiteralPath $licenseFile -Destination (Join-Path $destinationDirectory ([IO.Path]::GetFileName($licenseFile))) -Force
    }
}

Set-Content -LiteralPath (Join-Path $outputPath 'THIRD-PARTY-NOTICES.txt') -Value $noticeLines -Encoding utf8
$bom = @{
    bomFormat = 'CycloneDX'
    specVersion = '1.5'
    version = 1
    metadata = @{
        timestamp = [DateTime]::UtcNow.ToString('o')
        tools = @(@{ vendor = 'VRC Video Workbench'; name = 'New-ThirdPartyNotices.ps1'; version = '1' })
        component = @{ type = 'application'; name = 'VRC Video Workbench'; version = $env:APP_VERSION }
    }
    components = @($components)
}
$bom | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $outputPath 'sbom.cdx.json') -Encoding utf8
