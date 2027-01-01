[CmdletBinding(DefaultParameterSetName = 'Host')]
param(
    [Parameter(ParameterSetName = 'Host')][string]$PluginProject,
    [Parameter(ParameterSetName = 'Host')][switch]$L2,
    [Parameter(ParameterSetName = 'Host')][switch]$CheckUnload,
    [Parameter(Mandatory, ParameterSetName = 'Gallery')][switch]$Gallery
)
$ErrorActionPreference = 'Stop'
if ($L2 -and !$PluginProject) { throw 'L2 requires -PluginProject.' }
if ($CheckUnload -and !$L2) { throw 'CheckUnload requires -L2.' }
if ($PluginProject) {
    $PluginProject = (Get-Item -LiteralPath $PluginProject).FullName
    if ([IO.Path]::GetExtension($PluginProject) -ne '.csproj') { throw 'Pass the plugin .csproj file.' }
}
$previous = @{}
foreach ($key in 'PATH', 'DOTNET_ROOT', 'HeronWatchHost', 'HeronWatchPlugin', 'HeronPluginProject',
    'HeronPluginL2', 'HeronCheckUnload', 'HeronPluginTarget', 'HeronHMRProjects', 'CustomAfterMicrosoftCommonTargets') {
    $previous[$key] = [Environment]::GetEnvironmentVariable($key)
}
Push-Location $PSScriptRoot
try {
    if (Test-Path "$HOME/.dotnet/sdk/11.*") {
        $env:DOTNET_ROOT = "$HOME/.dotnet"
        $env:PATH = "$env:DOTNET_ROOT$([IO.Path]::PathSeparator)$env:PATH"
    }
    $env:HeronWatchHost = (!$Gallery).ToString().ToLowerInvariant()
    $env:HeronWatchPlugin = ([bool]$PluginProject).ToString().ToLowerInvariant()
    $env:HeronPluginProject = $PluginProject
    $env:HeronPluginL2 = $L2.IsPresent.ToString().ToLowerInvariant()
    $env:HeronCheckUnload = if ($CheckUnload) { '1' } else { '0' }
    if ($L2) {
        if ($env:CustomAfterMicrosoftCommonTargets) { throw 'Another MSBuild extension already uses CustomAfterMicrosoftCommonTargets.' }
        $env:HeronHMRProjects = $PluginProject
        $env:CustomAfterMicrosoftCommonTargets = Join-Path $PSScriptRoot 'Source/ClientFramework/Packaging/PluginWatch.targets'
    }
    $arguments = @()
    if ($PluginProject) {
        $target = dotnet msbuild $PluginProject -nologo -p:Configuration=Debug -getProperty:TargetPath
        if ($LASTEXITCODE -or !$target -or $target -is [array]) { throw 'Cannot resolve a single plugin entry assembly.' }
        $env:HeronPluginTarget = $target
        $package = Split-Path -Parent $target
        $arguments = @('--', '--plugins', $package)
    }
    if ($Gallery) { Set-Location Examples/ClientControls/Gallery }
    else { Set-Location Source/Client.Host }
    dotnet watch run @arguments
    if ($LASTEXITCODE) { throw "Heron watch exited with code $LASTEXITCODE" }
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key]) }
    Pop-Location
}
