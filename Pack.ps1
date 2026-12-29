#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Output = (Join-Path (Split-Path -Parent $PSScriptRoot) 'Publish/Heron'),
    [string]$Feed,
    [switch]$List,
    [switch]$ValidateOnly,
    [switch]$NuGetOnly,
    [switch]$ServerOnly,
    [ValidateSet('linux-amd64', 'windows-amd64')]
    [string]$ServerRuntime = 'linux-amd64',
    [string]$GoExecutable
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding

if ($ServerOnly) {
    if ($ValidateOnly) { throw '-ValidateOnly validates .NET packages; it cannot be combined with -ServerOnly.' }
    if ($NuGetOnly) { throw '-NuGetOnly and -ServerOnly are mutually exclusive.' }
    & (Join-Path $PSScriptRoot 'Pack.Server.ps1') -Output $Output -Runtime $ServerRuntime -GoExecutable $GoExecutable -List:$List
    return
}

function Invoke-Dotnet([string[]]$Arguments) {
    Push-Location $PSScriptRoot
    try {
        & dotnet @Arguments
        if ($LASTEXITCODE -ne 0) { throw "dotnet failed with exit code $LASTEXITCODE." }
    }
    finally { Pop-Location }
}

function Read-ProjectProperties([string]$Project) {
    $json = Invoke-Dotnet -Arguments @('msbuild', $Project, '-nologo', '-p:Configuration=Release', '-getProperty:IsPackable,PackageId,PackageVersion,EnablePackageValidation,PackageValidationBaselineVersion', '-getItem:ApiCompatSuppressionFile')
    ($json -join "`n" | ConvertFrom-Json).Properties
}

[xml]$versionFile = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Version.props') -Raw
$version = [string]$versionFile.Project.PropertyGroup.Version
[xml]$baseline = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Compatibility/Baseline.props') -Raw
$baselineVersion = [string]$baseline.Project.PropertyGroup.HeronContractBaselinePackageVersion
$baselineMajor = [int]$baseline.Project.PropertyGroup.HeronContractBaselineHostApiMajor
$hostApi = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Source/Client.Host/host-api.json') -Raw | ConvertFrom-Json).host_api
if ($hostApi -notmatch '\A(0|[1-9][0-9]*)(?:\.(0|[1-9][0-9]*))?\z') { throw "Invalid publishing host_api: $hostApi" }
$hostMajor = [int]$Matches[1]
if ($hostMajor -lt $baselineMajor) { throw "host_api $hostApi predates the contract baseline major $baselineMajor." }
# AI ships through its own build. Prune it before recursion to avoid scanning its pnpm workspace.
$sourceRoot = Join-Path $PSScriptRoot 'Source'
$projects = @(
    Get-ChildItem -LiteralPath $sourceRoot -Filter '*.csproj' -File
    Get-ChildItem -LiteralPath $sourceRoot -Directory | Where-Object Name -ne 'AI' | ForEach-Object {
        Get-ChildItem -LiteralPath $_.FullName -Filter '*.csproj' -Recurse -File
    }
)
$packages = @(foreach ($project in ($projects | Sort-Object FullName)) {
    $properties = Read-ProjectProperties $project.FullName
    if ($properties.IsPackable -ne 'true') { continue }
    if ($properties.PackageId -notmatch '\AHeron\.[A-Za-z0-9_.-]+\z') {
        throw "Package ID must start with Heron.: $($project.FullName)"
    }
    if ($properties.PackageVersion -ne $version) {
        throw "Package $($properties.PackageId) must use version $version from Version.props."
    }
    if ($properties.PackageId -in @('Heron.ClientFramework.Abstractions', 'Heron.ClientControls')) {
        if ($properties.EnablePackageValidation -ne 'true' -or $properties.PackageValidationBaselineVersion -ne $baselineVersion) {
            throw "Contract package validation must use the checked-in $baselineVersion baseline: $($properties.PackageId)"
        }
        $items = (Invoke-Dotnet -Arguments @('msbuild', $project.FullName, '-nologo', '-p:Configuration=Release', '-getItem:ApiCompatSuppressionFile') -join "`n" | ConvertFrom-Json).Items.ApiCompatSuppressionFile
        $existingSuppressions = @($items | Where-Object { $_ -and (Test-Path -LiteralPath $_.FullPath) })
        $defaultSuppressions = Join-Path $project.DirectoryName 'CompatibilitySuppressions.xml'
        if ($hostMajor -eq $baselineMajor -and ($existingSuppressions.Count -gt 0 -or (Test-Path -LiteralPath $defaultSuppressions))) {
            throw "API compatibility suppressions require a new host_api major: $($properties.PackageId) (host_api $hostApi)."
        }
    }
    [pscustomobject]@{ Project = $project.FullName; Id = $properties.PackageId; Version = $properties.PackageVersion }
})
if (@($packages.Id | Sort-Object -Unique).Count -ne $packages.Count) {
    throw 'Multiple projects declare the same package ID.'
}
$feedPackageIds = @(
    'Heron.AutomationTenants', 'Heron.ClientControls', 'Heron.ClientFramework.Abstractions',
    'Heron.ClientFramework.Desktop', 'Heron.ClientFramework.Desktop.AI', 'Heron.ClientFramework.Packaging', 'Heron.ClientFramework.Plugins', 'Heron.Core',
    'Heron.Perforce', 'Heron.Pregel', 'Heron.Pregel.Automation', 'Heron.Pregel.Avalonia'
)
foreach ($id in $feedPackageIds) {
    if ($id -notin $packages.Id) { throw "Consumer feed package is missing: $id" }
}
$outputDirectory = [System.IO.Path]::GetFullPath($Output, $PSScriptRoot)
if ($List) {
    $plan = [ordered]@{ Version = $version; HostApi = $hostApi; Baseline = $baselineVersion; Output = $outputDirectory; Feed = $Feed; FeedPackageIds = $feedPackageIds; Packages = $packages }
    if (!$NuGetOnly) { $plan.Server = "Heron.AutomationTenants.Server.$version.$ServerRuntime.tar.gz" }
    [pscustomobject]$plan | ConvertTo-Json -Depth 4
    return
}
# The product and the separately built AI workspace share this repository.
$dirty = & git -C $PSScriptRoot status --porcelain -- . ':(exclude)Source/AI'
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to inspect Heron git working tree.'
}
if (@($dirty).Count -gt 0 -and !$ValidateOnly) {
    throw "Refusing to pack with uncommitted changes in Heron. Commit first so package metadata records the exact commit."
}

# Only package archives are staged. Compilation uses each project's normal bin/obj directories.
$stagingRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'Publish/Heron/.pack-staging'
$staging = Join-Path $stagingRoot ([guid]::NewGuid().ToString('N'))
[System.IO.Directory]::CreateDirectory($staging) | Out-Null
foreach ($package in $packages) {
    try { Invoke-Dotnet -Arguments @('pack', $package.Project, '-c', 'Release', '--nologo', '-p:ApiCompatGenerateSuppressionFile=false', '-o', $staging) }
    catch { throw "Packing failed: $($package.Id). Archives retained at $staging. $_" }
}
$archives = @(foreach ($package in $packages) {
    $name = "$($package.Id).$($package.Version).nupkg"
    $source = Join-Path $staging $name
    if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Expected package was not produced: $name" }
    [pscustomobject]@{ Id = $package.Id; Name = $name; Source = $source; Sha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash }
})

# Inspect final bytes after compilation and assembly rewriting.
foreach ($archive in $archives) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($archive.Source)
    try {
        if ($archive.Id -eq 'Heron.ClientFramework.Desktop') {
            foreach ($required in @('lib/net10.0/Microsoft.Web.WebView2.Core.dll', 'licenses/Microsoft.Web.WebView2.LICENSE.txt')) {
                if ($null -eq $zip.GetEntry($required)) { throw "Missing runtime dependency or license in $($archive.Name): $required" }
            }
            if ($null -ne $zip.GetEntry('lib/net10.0/HeronAI.Facade.dll')) { throw "Desktop shell package must not carry HeronAI.Facade: $($archive.Name)" }
        }
        if ($archive.Id -eq 'Heron.ClientFramework.Desktop.AI') {
            if ($null -eq $zip.GetEntry('lib/net10.0/HeronAI.Facade.dll')) { throw "Missing runtime dependency in $($archive.Name): lib/net10.0/HeronAI.Facade.dll" }
        }
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -notmatch '(^|/)Heron\.[^/]+\.dll$') { continue }
            $stream = [System.IO.MemoryStream]::new()
            $inputStream = $entry.Open()
            try { $inputStream.CopyTo($stream) } finally { $inputStream.Dispose() }
            $stream.Position = 0
            $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
            try {
                foreach ($debug in $pe.ReadDebugDirectory()) {
                    if ($debug.Type -ne [System.Reflection.PortableExecutable.DebugDirectoryEntryType]::CodeView) { continue }
                    $pdbPath = $pe.ReadCodeViewDebugDirectoryData($debug).Path
                    if ($pdbPath -match '^[A-Za-z]:[\\/]|^\\\\' -or ($pdbPath.StartsWith('/') -and !$pdbPath.StartsWith('/_/'))) {
                        throw "Physical PDB path in $($archive.Name): $pdbPath"
                    }
                }
            }
            finally { $pe.Dispose(); $stream.Dispose() }
        }
    }
    finally { $zip.Dispose() }
}

function Copy-Archives([string]$Directory, [object[]]$SelectedArchives) {
    [System.IO.Directory]::CreateDirectory($Directory) | Out-Null
    $lock = [System.IO.File]::Open((Join-Path $Directory '.heron-pack.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        # Check the entire batch before adding anything to this destination.
        foreach ($archive in $SelectedArchives) {
            $destination = Join-Path $Directory $archive.Name
            if ((Test-Path -LiteralPath $destination) -and (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $archive.Sha256) {
                throw "Package version already contains different bytes: $destination. Use a new version. Archives retained at $staging"
            }
        }
        foreach ($archive in $SelectedArchives) {
            $destination = Join-Path $Directory $archive.Name
            if (!(Test-Path -LiteralPath $destination)) { [System.IO.File]::Copy($archive.Source, $destination, $false) }
            if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $archive.Sha256) {
                throw "Package copy failed verification: $destination"
            }
            Write-Host "$($archive.Name) $($archive.Sha256)"
        }
    }
    finally { $lock.Dispose() }
}

if (!$ValidateOnly) { Copy-Archives $outputDirectory $archives }
if (!$ValidateOnly -and ![string]::IsNullOrWhiteSpace($Feed)) {
    $feedArchives = @($archives | Where-Object { $_.Id -in $feedPackageIds })
    Copy-Archives ([System.IO.Path]::GetFullPath($Feed, $PSScriptRoot)) $feedArchives
}

$resolvedStaging = [System.IO.Path]::GetFullPath($staging)
$safeRoot = [System.IO.Path]::GetFullPath($stagingRoot) + [System.IO.Path]::DirectorySeparatorChar
if (!$resolvedStaging.StartsWith($safeRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean staging outside $safeRoot"
}
Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
if ($ValidateOnly) { Write-Host "Package validation passed; no archives delivered."; return }
Write-Host "Packages ready: $outputDirectory"
if (!$NuGetOnly) {
    & (Join-Path $PSScriptRoot 'Pack.Server.ps1') -Output $outputDirectory -Runtime $ServerRuntime -GoExecutable $GoExecutable
}
