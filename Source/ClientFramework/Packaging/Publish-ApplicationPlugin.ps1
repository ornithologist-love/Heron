#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppProject,
    [Parameter(Mandatory)][string]$PluginProject,
    [Parameter(Mandatory)][string]$OutputRoot,
    [Parameter(Mandatory)][string[]]$RequiredFiles,
    [string[]]$AppArguments = @()
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows x64 is required.' }
$HeronRoot = (Resolve-Path -LiteralPath "$PSScriptRoot/../../..").Path
$OutputRoot = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputRoot)).FullName
$staging = [IO.Directory]::CreateDirectory((Join-Path $OutputRoot ('.build-' + [guid]::NewGuid().ToString('N')))).FullName
$common = @('-c', 'Release', '-m:1', '--nologo', '--configfile', (Join-Path $HeronRoot 'nuget.config'),
    "-p:HeronSourceRoot=$HeronRoot", '-p:CopyOutputSymbolsToPublishDirectory=false')

function Assert-Payload([string]$Folder, [string[]]$Files) {
    foreach ($path in $Files) {
        $item = Get-Item -LiteralPath (Join-Path $Folder $path)
        if ($item.PSIsContainer -or $item.Length -eq 0) { throw "Missing product file: $path" }
    }
}

function Write-PluginArchive([string]$Directory, [string]$Name) {
    $temp = Join-Path $staging $Name
    [IO.Compression.ZipFile]::CreateFromDirectory($Directory, $temp, [IO.Compression.CompressionLevel]::Optimal, $false)
    $target = Join-Path $OutputRoot $Name
    [IO.File]::Copy($temp, $target, $true)
    Write-Host "$target  $((Get-FileHash -Algorithm SHA256 -LiteralPath $target).Hash)"
}


try {
    $app = Join-Path $staging "app-publish"
    $facade = Join-Path $staging "plugin-publish"
    $package = Join-Path $staging "package"
    $payload = [IO.Directory]::CreateDirectory((Join-Path $package 'App')).FullName
    dotnet publish $AppProject @common @AppArguments -r win-x64 --self-contained true -o $app
    if ($LASTEXITCODE) { throw "$AppProject publish failed." }
    dotnet publish $PluginProject @common --no-self-contained -o $facade
    if ($LASTEXITCODE) { throw "$PluginProject publish failed." }

    $manifest = Get-Content -LiteralPath (Join-Path $facade 'plugin.json') -Raw | ConvertFrom-Json
    $module = $manifest.modules[0].assembly
    $files = @('plugin.json', 'icon.png', 'navigation.png', $module, [IO.Path]::ChangeExtension($module, 'deps.json'))
    Assert-Payload $facade $files
    foreach ($file in $files) { Copy-Item -LiteralPath (Join-Path $facade $file) -Destination $package }

    foreach ($file in (Get-ChildItem -LiteralPath $app -File -Recurse)) {
        if ($file.Extension -in '.pdb', '.lib', '.exp' -or $file.Name -eq 'Microsoft.Web.WebView2.Core.xml') { continue }
        $target = Join-Path $payload ([IO.Path]::GetRelativePath($app, $file.FullName))
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy($file.FullName, $target)
    }
    Assert-Payload $payload $RequiredFiles
    Write-PluginArchive $package "$($manifest.id)-$($manifest.version)-win-x64.zip"
}
finally {
    $resolved = (Resolve-Path -LiteralPath $staging).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $OutputRoot -and [IO.Path]::GetFileName($resolved) -match '^\.build-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
