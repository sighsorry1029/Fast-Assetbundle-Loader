#requires -Version 7.0
<#
.SYNOPSIS
Checks completed-cache reservation races against a built loader DLL without running Unity.
.DESCRIPTION
Run in a fresh pwsh process after building. Uses isolated temporary cache directories;
does not initialize Harmony, deploy files, or call Unity native methods.
#>
[CmdletBinding()]
param(
    [string] $LoaderPath,
    [string] $GamePath,
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$projectPath = Join-Path $PSScriptRoot '../FastAssetBundleLoader.csproj'
$evaluationArguments = @('msbuild', $projectPath, '-nologo', "-p:Configuration=$Configuration", '-getProperty:TargetPath,BepInExPath,CorlibPath')
if ($GamePath) {
    $evaluationArguments += "-p:GamePath=$([IO.Path]::GetFullPath($GamePath))"
}
$evaluationOutput = & dotnet @evaluationArguments
if ($LASTEXITCODE -ne 0) {
    throw 'Could not evaluate the loader project paths.'
}
$properties = ($evaluationOutput -join [Environment]::NewLine | ConvertFrom-Json).Properties
if (!$LoaderPath) {
    $LoaderPath = $properties.TargetPath
}
$LoaderPath = (Resolve-Path -LiteralPath $LoaderPath).Path
$dependencyDirectories = @((Join-Path $properties.BepInExPath 'core'), $properties.CorlibPath)

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

public static class CacheReservationVerifier
{
    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int TimeoutMs = 5000;

    public static void Run(string loaderPath, string[] dependencyDirectories, string testDirectory)
    {
        ResolveEventHandler resolver = (sender, args) =>
        {
            string name = new AssemblyName(args.Name).Name + ".dll";
            foreach (string directory in dependencyDirectories)
            {
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            Assembly loader = Assembly.LoadFrom(loaderPath);
            Type hooks = loader.GetType("FastAssetBundleLoader.RuntimeHooks", true);
            Type logType = Assembly.Load("BepInEx").GetType("BepInEx.Logging.ManualLogSource", true);
            object logger = Activator.CreateInstance(logType, new object[] { "CacheReservationVerifier" });
            hooks.GetProperty("Logger", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, logger);
            try
            {
                VerifyCase(loader, Path.Combine(testDirectory, "skipped"), false);
                VerifyCase(loader, Path.Combine(testDirectory, "cached"), true);
            }
            finally
            {
                hooks.GetProperty("Logger", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, null);
                ((IDisposable)logger).Dispose();
            }
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    private static void VerifyCase(Assembly loader, string cacheDirectory, bool cached)
    {
        Directory.CreateDirectory(cacheDirectory);
        Type storeType = loader.GetType("FastAssetBundleLoader.Managers.MetadataStore", true);
        object store = Activator.CreateInstance(storeType, new object[]
        {
            Path.Combine(cacheDirectory, "metadata.tsv"), cacheDirectory, 0
        });
        Thread worker = null;
        try
        {
            Type managerType = loader.GetType("FastAssetBundleLoader.Managers.AssetBundleCacheManager", true);
            object manager = Activator.CreateInstance(managerType, new object[] { cacheDirectory, store, 0 });
            object queueLock = managerType.GetField("m_QueueLock", InstanceFields).GetValue(manager);
            MethodInfo lookup = managerType.GetMethod("TryUseKnownHash", InstanceFields);
            RuntimeHelpers.PrepareMethod(lookup.MethodHandle);
            string hash = new string('A', 32);
            string cachedPath = Path.Combine(cacheDirectory, hash + ".assetbundle");
            byte[] cacheBytes = CreateHeaderFixture();
            var source = new UnreadableSource();
            object[] arguments = { source, hash, null };
            object result = null;
            Exception failure = null;

            worker = new Thread(() =>
            {
                try { result = lookup.Invoke(manager, arguments); }
                catch (Exception exception) { failure = exception; }
            });
            worker.IsBackground = true;

            Monitor.Enter(queueLock);
            try
            {
                worker.Start();
                var timeout = Stopwatch.StartNew();
                // The empty store has no scheduled flush. The queue lock is the only
                // contended application lock before source access in this invocation.
                while ((worker.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
                {
                    Require(worker.IsAlive, "Lookup exited before waiting for the queue reservation: " + failure);
                    Require(timeout.ElapsedMilliseconds < TimeoutMs, "Lookup did not wait for the queue reservation.");
                    Thread.Sleep(10);
                }

                if (cached) File.WriteAllBytes(cachedPath, cacheBytes);
                storeType.GetMethod(cached ? "SaveCached" : "SaveSkipped").Invoke(store, new object[] { hash });
            }
            finally
            {
                Monitor.Exit(queueLock);
            }

            Require(worker.Join(TimeoutMs), "Lookup did not complete after releasing the reservation lock.");
            Require(failure == null, "Lookup failed instead of reusing the completed entry: " + failure);
            Require((bool)result == cached, "Lookup returned the wrong cache result.");
            Require((string)arguments[2] == (cached ? cachedPath : string.Empty), "Lookup returned the wrong cache path.");
            Require(source.AccessCount == 0, "Lookup accessed the source after the entry had completed.");
            var inFlight = (HashSet<string>)managerType.GetField("m_InFlightHashes", InstanceFields).GetValue(manager);
            Require(inFlight.Count == 0, "Lookup leaked its in-flight reservation.");
            object pending = managerType.GetField("m_PendingBundles", InstanceFields).GetValue(manager);
            Require((int)pending.GetType().GetProperty("Count").GetValue(pending) == 0, "Lookup queued redundant work.");
            Require(!(bool)managerType.GetField("m_IsProcessingQueue", InstanceFields).GetValue(manager), "Lookup started a queue worker.");
            Require(Directory.GetFiles(Path.Combine(cacheDirectory, "temp")).Length == 0, "Lookup left a temporary source file.");
            if (cached)
            {
                Require(File.Exists(cachedPath), "Lookup deleted the completed cache file.");
                Require(Convert.ToBase64String(File.ReadAllBytes(cachedPath)) == Convert.ToBase64String(cacheBytes),
                    "Lookup modified the completed cache file.");
            }
            Console.WriteLine("PASS: completed " + (cached ? "cache" : "skip") + " entry wins the reservation race.");
        }
        finally
        {
            if (worker != null && worker.IsAlive && !worker.Join(TimeoutMs))
                throw new InvalidOperationException("Test worker did not terminate; run this script in a fresh process.");
            ((Timer)storeType.GetField("m_FlushTimer", InstanceFields).GetValue(store)).Dispose();
            var exitHandler = (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), store,
                storeType.GetMethod("OnProcessExit", InstanceFields));
            AppDomain.CurrentDomain.ProcessExit -= exitHandler;
        }
    }

    private static byte[] CreateHeaderFixture()
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            WriteBigEndian(writer, 6, 4);
            writer.Write((byte)0);
            writer.Write((byte)0);
            WriteBigEndian(writer, 38, 8);
            WriteBigEndian(writer, 1, 4);
            WriteBigEndian(writer, 1, 4);
            WriteBigEndian(writer, 0, 4);
            writer.Write(new byte[] { 1, 2, 3, 4 });
            return stream.ToArray();
        }
    }

    private static void WriteBigEndian(BinaryWriter writer, long value, int bytes)
    {
        for (int shift = (bytes - 1) * 8; shift >= 0; shift -= 8) writer.Write((byte)(value >> shift));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class UnreadableSource : Stream
    {
        public int AccessCount;
        private void Reject()
        {
            Interlocked.Increment(ref AccessCount);
            throw new InvalidOperationException("Completed entries must not read or copy the source.");
        }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { Reject(); return 0; } }
        public override long Position { get { Reject(); return 0; } set { Reject(); } }
        public override void Flush() { Reject(); }
        public override int Read(byte[] buffer, int offset, int count) { Reject(); return 0; }
        public override long Seek(long offset, SeekOrigin origin) { Reject(); return 0; }
        public override void SetLength(long value) { Reject(); }
        public override void Write(byte[] buffer, int offset, int count) { Reject(); }
    }
}
'@

$temporaryParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
$testDirectory = Join-Path $temporaryParent ('FastAssetBundleLoader-Reservation-' + [Guid]::NewGuid().ToString('N'))
try {
    [CacheReservationVerifier]::Run($LoaderPath, $dependencyDirectories, $testDirectory)
}
finally {
    if (Test-Path -LiteralPath $testDirectory) {
        $cleanupPath = [IO.Path]::GetFullPath($testDirectory)
        if ([IO.Path]::GetDirectoryName($cleanupPath) -ne $temporaryParent -or
            [IO.Path]::GetFileName($cleanupPath) -notmatch '^FastAssetBundleLoader-Reservation-[a-f0-9]{32}$') {
            throw "Refusing to clean an unexpected test directory: $cleanupPath"
        }
        Remove-Item -LiteralPath $cleanupPath -Recurse -Force
    }
}
