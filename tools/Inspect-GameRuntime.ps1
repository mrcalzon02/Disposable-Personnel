# Read-only discovery on an authorized runner. Does not start or modify the game.
# Supply paths from runner configuration; output only file names, versions and hashes.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$GameRoot,
    [string]$McmDll
)
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GameRoot 'Quasimorph_Data\Managed'
if (-not (Test-Path -LiteralPath $managed -PathType Container)) {
    throw 'Quasimorph managed assembly directory not found at supplied game root.'
}
$wanted = @('Assembly-CSharp.dll','0Harmony.dll','UnityEngine.CoreModule.dll','UnityEngine.UI.dll','Unity.TextMeshPro.dll','netstandard.dll','mscorlib.dll')
$results = @()
foreach ($name in $wanted) {
    $path = Join-Path $managed $name
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $file = Get-Item -LiteralPath $path
        $results += [pscustomobject]@{ name=$name; present=$true; fileVersion=$file.VersionInfo.FileVersion; sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    } else {
        $results += [pscustomobject]@{ name=$name; present=$false }
    }
}
if ($McmDll) {
    if (-not (Test-Path -LiteralPath $McmDll -PathType Leaf)) { throw 'Supplied MCM assembly not found.' }
    $file = Get-Item -LiteralPath $McmDll
    $results += [pscustomobject]@{ name='MCM'; present=$true; fileVersion=$file.VersionInfo.FileVersion; sha256=(Get-FileHash -LiteralPath $McmDll -Algorithm SHA256).Hash }
}
[pscustomobject]@{ schemaVersion=1; collectedUtc=[DateTime]::UtcNow.ToString('o'); assemblies=$results; note='File inventory only; native type/signature discovery and headed validation remain required.' } | ConvertTo-Json -Depth 5
if (-not ($results | Where-Object { $_.name -eq 'Assembly-CSharp.dll' -and $_.present })) { exit 2 }
