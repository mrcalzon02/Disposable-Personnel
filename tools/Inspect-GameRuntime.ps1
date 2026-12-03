# Read-only discovery on an authorized runner. Does not start or modify the game.
# Supply paths from runner configuration. Use -InspectSignatures in Windows
# PowerShell 5.1 to include selected public loader and UI metadata.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$GameRoot,
    [string]$McmDll,
    [switch]$InspectSignatures
)

function Get-TypeProbe($Assembly, $Probe) {
    $name = $Probe.name
    try {
        $type = $Assembly.GetType($name, $false, $false)
        if ($null -eq $type -or -not $type.IsVisible) {
            return [pscustomobject]@{ name=$name; status='public_type_missing' }
        }
        $flags = [Reflection.BindingFlags]'Public, Instance, Static, DeclaredOnly'
        $methods = @($type.GetMethods($flags) | Where-Object {
            -not $_.IsSpecialName -and ($null -eq $Probe.methods -or $_.Name -cin $Probe.methods)
        } | Sort-Object { $_.ToString() } | ForEach-Object {
            [pscustomobject]@{
                signature=$_.ToString()
                static=$_.IsStatic
                parameters=@($_.GetParameters() | ForEach-Object {
                    [pscustomobject]@{ name=$_.Name; type=$_.ParameterType.ToString(); out=$_.IsOut }
                })
            }
        })
        $constants = @()
        if ($type.IsEnum) {
            $constants = @($type.GetFields($flags) | Where-Object IsLiteral | Sort-Object Name | ForEach-Object {
                [pscustomobject]@{ name=$_.Name; value=$_.GetRawConstantValue() }
            })
        }
        $status = if ($null -ne $Probe.methods -and $methods.Count -eq 0) { 'public_method_missing' } else { 'read' }
        return [pscustomobject]@{
            name=$name
            status=$status
            constructors=@($type.GetConstructors($flags) | ForEach-Object { $_.ToString() } | Sort-Object)
            methods=$methods
            properties=@($type.GetProperties($flags) | ForEach-Object { $_.ToString() } | Sort-Object)
            enumConstants=$constants
        }
    } catch {
        return [pscustomobject]@{ name=$name; status='metadata_error'; errorType=$_.Exception.GetBaseException().GetType().Name }
    }
}

function Get-AssemblyProbe([string]$Path, $Probes, $Context) {
    if (-not $Path) { return [pscustomobject]@{ status='not_supplied' } }
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return [pscustomobject]@{ status='assembly_missing' }
    }
    try {
        if ($null -ne $Context) {
            $assembly = $Context.LoadFromAssemblyPath($Path)
        } else {
            $assembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom($Path)
        }
        return [pscustomobject]@{
            status='read'
            assemblyVersion=$assembly.GetName().Version.ToString()
            moduleVersionId=$assembly.ManifestModule.ModuleVersionId.ToString()
            types=@($Probes | ForEach-Object { Get-TypeProbe $assembly $_ })
        }
    } catch {
        return [pscustomobject]@{ status='metadata_error'; errorType=$_.Exception.GetBaseException().GetType().Name }
    }
}

function Get-SignatureProbe([string]$Managed, [string]$McmPath) {
    $gameTypes = @(
        @{ name='MGSC.Hook' },
        @{ name='MGSC.HookAttribute' },
        @{ name='MGSC.ModHookType' },
        @{ name='MGSC.IModContext' },
        @{ name='MGSC.MainMenuScreen' },
        @{ name='MGSC.MainMenuUI' },
        @{ name='MGSC.GameSettingsScreen' },
        @{ name='MGSC.GameSettingsPage' },
        @{ name='MGSC.ESettingsPage' },
        @{ name='MGSC.OptionsScreen' },
        @{ name='MGSC.PauseScreen' },
        @{ name='MGSC.PauseMenuScreen' }
    )
    $mcmTypes = @(
        @{ name='ModConfigMenu.ModConfigMenuAPI'; methods=@('RegisterModConfig') },
        @{ name='ModConfigMenu.ModConfigMenuAPI+ConfigStoredDelegate'; methods=@('Invoke') }
    )
    $searchFolders = @($Managed)
    if ($McmPath) { $searchFolders += Split-Path -Parent $McmPath }

    $context = $null
    $resolve = $null
    try {
        if ($PSVersionTable.PSEdition -eq 'Desktop') {
            $reader = 'reflection_only'
            $resolverScript = {
                param($sender, $eventArgs)
                $reference = [Reflection.AssemblyName]::new($eventArgs.Name)
                if ($reference.Name -eq [IO.Path]::GetFileName($reference.Name)) {
                    foreach ($folder in $searchFolders) {
                        $candidate = Join-Path $folder ($reference.Name + '.dll')
                        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                            try { return [Reflection.Assembly]::ReflectionOnlyLoadFrom($candidate) } catch { }
                        }
                    }
                }
                try { return [Reflection.Assembly]::ReflectionOnlyLoad($eventArgs.Name) } catch { return $null }
            }
            $resolve = [ResolveEventHandler]$resolverScript.GetNewClosure()
            [AppDomain]::CurrentDomain.add_ReflectionOnlyAssemblyResolve($resolve)
        } else {
            $reader = 'metadata_load_context'
            if (-not ('System.Reflection.MetadataLoadContext' -as [type])) {
                $metadataLibrary = Join-Path $PSHOME 'System.Reflection.MetadataLoadContext.dll'
                if (-not (Test-Path -LiteralPath $metadataLibrary -PathType Leaf)) {
                    return [pscustomobject]@{ status='reader_unavailable'; reader=$reader }
                }
                Add-Type -Path $metadataLibrary
            }
            $trustedAssemblies = [AppContext]::GetData('TRUSTED_PLATFORM_ASSEMBLIES') -split [IO.Path]::PathSeparator
            [string[]]$references = @($trustedAssemblies) + @(
                Get-ChildItem -LiteralPath $searchFolders -Filter '*.dll' -File | ForEach-Object FullName
            )
            $resolver = [System.Reflection.PathAssemblyResolver]::new($references)
            $context = [System.Reflection.MetadataLoadContext]::new($resolver, 'System.Private.CoreLib')
        }
        return [pscustomobject]@{
            status='collected'
            reader=$reader
            game=Get-AssemblyProbe (Join-Path $Managed 'Assembly-CSharp.dll') $gameTypes $context
            mcm=Get-AssemblyProbe $McmPath $mcmTypes $context
        }
    } catch {
        return [pscustomobject]@{ status='reader_error'; reader=$reader; errorType=$_.Exception.GetBaseException().GetType().Name }
    } finally {
        if ($null -ne $resolve) { [AppDomain]::CurrentDomain.remove_ReflectionOnlyAssemblyResolve($resolve) }
        if ($null -ne $context) { $context.Dispose() }
    }
}

$ErrorActionPreference = 'Stop'
$managed = Join-Path (Join-Path $GameRoot 'Quasimorph_Data') 'Managed'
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
    $mcmFile = Get-Item -LiteralPath $McmDll
    $results += [pscustomobject]@{ name='MCM'; present=$true; fileVersion=$mcmFile.VersionInfo.FileVersion; sha256=(Get-FileHash -LiteralPath $McmDll -Algorithm SHA256).Hash }
}
$report = [ordered]@{ schemaVersion=1; collectedUtc=[DateTime]::UtcNow.ToString('o'); assemblies=$results; note='File inventory only; native type/signature discovery and headed validation remain required.' }
if ($InspectSignatures) {
    $managedPath = (Get-Item -LiteralPath $managed).FullName
    $mcmPath = if ($McmDll) { $mcmFile.FullName }
    $report['signatureProbe'] = Get-SignatureProbe $managedPath $mcmPath
    $report['note'] = 'Selected public metadata only. Installed-runtime behavior and headed validation remain required.'
}
[pscustomobject]$report | ConvertTo-Json -Depth 12
if (-not ($results | Where-Object { $_.name -eq 'Assembly-CSharp.dll' -and $_.present })) { exit 2 }
