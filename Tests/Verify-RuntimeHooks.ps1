#Requires -Version 7.0
param (
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',
    [string] $GamePath = ''
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\FastAssetBundleLoader.csproj'
$msbuildArguments = @('msbuild', $project, '-nologo', "-p:Configuration=$Configuration", '-getProperty:BepInExPath,CorlibPath,TargetPath')
if ($GamePath) { $msbuildArguments += "-p:GamePath=$GamePath" }
$propertiesJson = & dotnet @msbuildArguments
if ($LASTEXITCODE -ne 0) { throw 'Could not evaluate the loader project.' }
$properties = ($propertiesJson | ConvertFrom-Json).Properties

# Inspect and invoke only managed bypass paths. Do not initialize BepInEx,
# install Harmony patches, or invoke Unity native asset loading outside the game.
foreach ($path in @(
    (Join-Path $properties.BepInExPath 'core\0Harmony.dll'),
    (Join-Path $properties.BepInExPath 'core\Mono.Cecil.dll'),
    (Join-Path $properties.BepInExPath 'core\BepInEx.dll'),
    (Join-Path $properties.CorlibPath 'UnityEngine.CoreModule.dll'),
    (Join-Path $properties.CorlibPath 'UnityEngine.AssetBundleModule.dll'),
    $properties.TargetPath
)) {
    if (!(Test-Path -LiteralPath $path)) { throw "Missing $path. Build the loader first." }
    [void][Reflection.Assembly]::LoadFrom($path)
}

$assembly = [Reflection.Assembly]::LoadFrom($properties.TargetPath)
$hooks = $assembly.GetType('FastAssetBundleLoader.RuntimeHooks', $true)
$staticPrivate = [Reflection.BindingFlags]'Static,NonPublic'
$script:checks = 0
function Assert-Contract([bool] $Condition, [string] $Name) {
    if (!$Condition) { throw $Name }
    $script:checks++
    Write-Output "PASS $Name"
}

Add-Type -TypeDefinition @'
using System.IO;
public sealed class LoaderInspectionProbeStream : MemoryStream
{
    public int Inspections { get; private set; }
    public override bool CanSeek { get { Inspections++; return false; } }
}
'@

foreach ($name in @('RedirectLoadFromStream', 'RedirectLoadFromStreamAsync', 'RedirectLoadFromMemory', 'RedirectLoadFromMemoryAsync')) {
    $method = $hooks.GetMethod($name, $staticPrivate)
    Assert-Contract ($method.GetParameters().Name -contains '__runOriginal') "$name accepts HarmonyX original-execution state"
    $probe = [LoaderInspectionProbeStream]::new()
    try {
        $inputValue = if ($name -like '*Stream*') { $probe } else { $null }
        $arguments = [object[]]@($inputValue, [uint32]0, $false, $null)
        $runOriginal = $method.Invoke($null, $arguments)
        Assert-Contract ((!$runOriginal) -and $probe.Inspections -eq 0 -and $null -eq $arguments[3]) "$name preserves a previous prefix's skip without inspecting input"

        $arguments = [object[]]@($inputValue, [uint32]123, $true, $null)
        $runOriginal = $method.Invoke($null, $arguments)
        Assert-Contract ($runOriginal -and $probe.Inspections -eq 0 -and $null -eq $arguments[3]) "$name leaves nonzero CRC validation to the original"
    }
    finally { $probe.Dispose() }
}

foreach ($name in @('RedirectLoadFromStream', 'RedirectLoadFromStreamAsync')) {
    $method = $hooks.GetMethod($name, $staticPrivate)
    $probe = [LoaderInspectionProbeStream]::new()
    try {
        $arguments = [object[]]@($probe, [uint32]0, $true, $null)
        Assert-Contract ($method.Invoke($null, $arguments) -and $probe.Inspections -eq 1) "$name bypasses a nonseekable stream"
    }
    finally { $probe.Dispose() }

    $stream = [IO.MemoryStream]::new([byte[]]@(1, 2, 3, 4))
    try {
        $stream.Position = 2
        $arguments = [object[]]@($stream, [uint32]0, $true, $null)
        Assert-Contract ($method.Invoke($null, $arguments) -and $stream.Position -eq 2 -and $stream.CanRead) "$name preserves a nonzero position and caller stream ownership"
    }
    finally { $stream.Dispose() }
}

$fileLoggerProperty = $hooks.GetProperty('Logger', $staticPrivate)
$previousFileLogger = $fileLoggerProperty.GetValue($null)
$fileLogger = [BepInEx.Logging.ManualLogSource]::new('FileBypassVerifier')
$script:fileInspectionLogs = 0
$logHandler = [EventHandler[BepInEx.Logging.LogEventArgs]] { param($sender, $eventArgs) $script:fileInspectionLogs++ }
$missingFile = Join-Path ([IO.Path]::GetTempPath()) ('MissingBundle-' + [Guid]::NewGuid().ToString('N'))
try {
    $fileLogger.add_LogEvent($logHandler)
    $fileLoggerProperty.SetValue($null, $fileLogger)
    $arguments = [object[]]@([string]$missingFile, $true)
    $hooks.GetMethod('RedirectLoadFromFile', $staticPrivate).Invoke($null, $arguments)
    Assert-Contract ($script:fileInspectionLogs -eq 1) 'An active file prefix attempts inspection and reports the missing file'

    $vanilla = $hooks.GetField('s_VanillaBundles', $staticPrivate)
    $previousVanilla = $vanilla.GetValue($null)
    try {
        $vanilla.SetValue($null, [Activator]::CreateInstance($vanilla.FieldType, [object[]]@([string]$missingFile)))
        $bundle = [string](Join-Path $missingFile 'SoftRef/Bundles/10ba9da1')
        $script:fileInspectionLogs = 0
        $arguments = [object[]]@($bundle, $true)
        $hooks.GetMethod('RedirectLoadFromFile', $staticPrivate).Invoke($null, $arguments)
        Assert-Contract ($script:fileInspectionLogs -eq 0 -and $arguments[0] -eq $bundle) 'Vanilla files bypass inspection before opening the source'
        $arguments = [object[]]@($bundle, [uint64]0, $true)
        $hooks.GetMethod('RedirectLoadFromFileWithOffset', $staticPrivate).Invoke($null, $arguments)
        Assert-Contract ($script:fileInspectionLogs -eq 0 -and $arguments[0] -eq $bundle) 'Zero-offset vanilla loads also bypass inspection'
        $arguments = [object[]]@([string](Join-Path $missingFile 'Mods/SoftRef/Bundles/10ba9da1'), $true)
        $hooks.GetMethod('RedirectLoadFromFile', $staticPrivate).Invoke($null, $arguments)
        Assert-Contract ($script:fileInspectionLogs -eq 1) 'Mod paths with the same suffix still attempt inspection'
    }
    finally { $vanilla.SetValue($null, $previousVanilla) }

    foreach ($name in @('RedirectLoadFromFile', 'RedirectLoadFromFileWithOffset')) {
        $method = $hooks.GetMethod($name, $staticPrivate)
        Assert-Contract ($method.GetParameters().Name -contains '__runOriginal') "$name accepts HarmonyX original-execution state"
        $script:fileInspectionLogs = 0
        $arguments = if ($name -eq 'RedirectLoadFromFile') {
            [object[]]@([string]$missingFile, $false)
        } else {
            [object[]]@([string]$missingFile, [uint64]0, $false)
        }
        $method.Invoke($null, $arguments)
        Assert-Contract ($arguments[0] -eq $missingFile -and $script:fileInspectionLogs -eq 0) "$name preserves an earlier skip without inspecting the file"
    }
}
finally {
    $fileLogger.remove_LogEvent($logHandler)
    $fileLoggerProperty.SetValue($null, $previousFileLogger)
    $fileLogger.Dispose()
}

$arguments = [object[]]@('unused-offset-bundle', [uint64]1, $true)
$hooks.GetMethod('RedirectLoadFromFileWithOffset', $staticPrivate).Invoke($null, $arguments)
Assert-Contract ($arguments[0] -eq 'unused-offset-bundle') 'File loading preserves nonzero offsets'

$guard = $hooks.GetField('s_IsLoadingCachedBundle', $staticPrivate)
$previousGuard = $guard.GetValue($null)
try {
    $guard.SetValue($null, $true)
    $arguments = [object[]]@('unused-recursive-bundle', $true)
    $hooks.GetMethod('RedirectLoadFromFile', $staticPrivate).Invoke($null, $arguments)
    Assert-Contract ($arguments[0] -eq 'unused-recursive-bundle') 'Cached-file reentry does not inspect its input'
}
finally { $guard.SetValue($null, $previousGuard) }

$bundleType = [UnityEngine.AssetBundle]
foreach ($name in @('LoadFromFile', 'LoadFromFileAsync')) {
    foreach ($signature in @(
        ,([type[]]@([string]))
        ,([type[]]@([string], [uint32]))
        ,([type[]]@([string], [uint32], [uint64]))
    )) {
        Assert-Contract ($null -ne $bundleType.GetMethod($name, [type[]]$signature)) "Installed Unity has $name with $($signature.Count) arguments"
    }
}
foreach ($name in @('LoadFromStreamInternal', 'LoadFromStreamAsyncInternal', 'LoadFromMemory_Internal', 'LoadFromMemoryAsync_Internal')) {
    Assert-Contract ($null -ne $bundleType.GetMethod($name, [Reflection.BindingFlags]'Static,Public,NonPublic')) "Installed Unity has $name"
}

# Invoke only the lock factory, leaving the production static lease and lifecycle untouched.
$acquireLock = $hooks.GetMethod('TryAcquireCacheLock', $staticPrivate)
$loggerProperty = $hooks.GetProperty('Logger', $staticPrivate)
$previousLogger = $loggerProperty.GetValue($null)
$testLogger = [BepInEx.Logging.ManualLogSource]::new('CacheLockVerifier')
$temporaryParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
$testDirectory = Join-Path $temporaryParent ('FastAssetBundleLoader-Lock-' + [Guid]::NewGuid().ToString('N'))
$firstLease = $null
$secondLease = $null
$reopenedLease = $null
try {
    [void][IO.Directory]::CreateDirectory($testDirectory)
    $loggerProperty.SetValue($null, $testLogger)
    $firstLease = $acquireLock.Invoke($null, [object[]]@([string]$testDirectory))
    Assert-Contract ($null -ne $firstLease) 'An available shared cache admits its first lease'

    $secondLease = $acquireLock.Invoke($null, [object[]]@([string]$testDirectory))
    Assert-Contract ($null -eq $secondLease) 'A held cache lease rejects another handle without throwing'

    $firstLease.Dispose()
    $firstLease = $null
    Assert-Contract ([IO.File]::Exists((Join-Path $testDirectory '.cache.lock'))) 'Releasing the handle leaves the cache lock file in place'

    $reopenedLease = $acquireLock.Invoke($null, [object[]]@([string]$testDirectory))
    Assert-Contract ($null -ne $reopenedLease) 'A remaining lock file does not prevent a new lease after handle release'
}
finally {
    if ($null -ne $firstLease) { $firstLease.Dispose() }
    if ($null -ne $secondLease) { $secondLease.Dispose() }
    if ($null -ne $reopenedLease) { $reopenedLease.Dispose() }
    $loggerProperty.SetValue($null, $previousLogger)
    $testLogger.Dispose()
    if (Test-Path -LiteralPath $testDirectory) {
        $cleanupPath = [IO.Path]::GetFullPath($testDirectory)
        if ([IO.Path]::GetDirectoryName($cleanupPath) -ne $temporaryParent -or
            [IO.Path]::GetFileName($cleanupPath) -notmatch '^FastAssetBundleLoader-Lock-[a-f0-9]{32}$') {
            throw "Refusing to clean an unexpected test directory: $cleanupPath"
        }
        Remove-Item -LiteralPath $cleanupPath -Recurse -Force
    }
}

Write-Output "Passed $script:checks managed hook, target, and same-process lease checks. Unity execution, Harmony patch ordering, and cross-process behavior still require runtime tests."
