param([switch]$Plugin, [switch]$L2, [switch]$CheckUnload)
$ErrorActionPreference = 'Stop'
$watch = Join-Path $PSScriptRoot '../../Watch-Heron.ps1'
if ($Plugin) {
    & $watch -PluginProject (Join-Path $PSScriptRoot 'Gallery.Plugin/Heron.Plugin.Gallery.csproj') -L2:$L2 -CheckUnload:$CheckUnload
} else {
    if ($L2 -or $CheckUnload) { throw 'L2 and CheckUnload require -Plugin.' }
    & $watch -Gallery
}
