using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEngine;
using FastAssetBundleLoader.Helpers;

namespace FastAssetBundleLoader.Managers;

internal sealed class AssetBundleCacheManager
{
    internal enum CacheLookupResult
    {
        Miss,
        Cached,
        Skip
    }

    private readonly string m_CachePath;
    private readonly MetadataStore m_MetadataStore;
    private readonly int m_MinimumFreeDiskSpaceGb;
    private readonly string m_TempPath;
    private readonly object m_QueueLock = new();
    private readonly HashSet<string> m_InFlightHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<PendingBundle> m_PendingBundles = new();
    private bool m_IsProcessingQueue;

    public AssetBundleCacheManager(string cachePath, MetadataStore metadataStore, int minimumFreeDiskSpaceGb)
    {
        m_CachePath = cachePath;
        m_MetadataStore = metadataStore;
        m_MinimumFreeDiskSpaceGb = minimumFreeDiskSpaceGb;
        m_TempPath = Path.Combine(cachePath, "temp");

        Directory.CreateDirectory(m_CachePath);
        Directory.CreateDirectory(m_TempPath);

        DeleteTemporaryFiles();
    }

    // False keeps the original load; cache creation may still have been queued.
    public bool TryGetCachedPathOrQueue(Stream stream, [NotNullWhen(true)] out string cachedPath)
    {
        cachedPath = string.Empty;

        if (!BundleHelper.HasSupportedUnityFsHeader(stream))
        {
            return false;
        }

        var fingerprint = StreamFingerprint.TryCompute(stream);
        if (fingerprint != null && m_MetadataStore.TryGetStreamHash(fingerprint, out var knownHash))
        {
            // A hint may only reuse a live entry. Never create or overwrite a cache from a hint.
            var lookup = TryResolveExistingCache(knownHash, out var resolvedPath);
            if (lookup != CacheLookupResult.Miss)
            {
                cachedPath = resolvedPath ?? string.Empty;
                return lookup == CacheLookupResult.Cached;
            }
        }

        var originalHash = HashingHelper.ComputeHash(stream);
        if (fingerprint != null)
        {
            m_MetadataStore.RememberStreamHash(fingerprint, originalHash);
        }

        return TryUseKnownHash(stream, originalHash, out cachedPath);
    }

    public bool TryGetCachedPathOrQueue(byte[] binary, [NotNullWhen(true)] out string cachedPath)
    {
        using var stream = new MemoryStream(binary, 0, binary.Length, writable: false, publiclyVisible: true);
        return TryGetCachedPathOrQueue(stream, out cachedPath);
    }

    private bool TryUseKnownHash(Stream stream, string originalHash, [NotNullWhen(true)] out string cachedPath)
    {
        cachedPath = string.Empty;

        var lookupResult = TryResolveExistingCache(originalHash, out var resolvedPath);
        if (lookupResult == CacheLookupResult.Cached)
        {
            cachedPath = resolvedPath!;
            return true;
        }

        if (lookupResult == CacheLookupResult.Skip)
        {
            return false;
        }

        lock (m_QueueLock)
        {
            if (!m_InFlightHashes.Add(originalHash))
            {
                return false;
            }
        }

        string? tempFilePath = null;
        var queued = false;

        try
        {
            // Another job may have finished between the first lookup and this reservation.
            lookupResult = TryResolveExistingCache(originalHash, out resolvedPath);
            if (lookupResult == CacheLookupResult.Cached)
            {
                cachedPath = resolvedPath!;
                return true;
            }

            if (lookupResult == CacheLookupResult.Skip)
            {
                return false;
            }

            if (!DriveHelper.HasDriveSpaceOnPath(m_CachePath, m_MinimumFreeDiskSpaceGb))
            {
                RuntimeHooks.Logger.LogWarning($"Skipping cache creation because free space is below {m_MinimumFreeDiskSpaceGb} GB.");
                return false;
            }

            PendingBundle pendingBundle;
            if (stream is FileStream fileStream)
            {
                pendingBundle = new PendingBundle(fileStream.Name, originalHash, deleteSourceAfterCaching: false);
            }
            else
            {
                tempFilePath = Path.Combine(m_TempPath, $"{Guid.NewGuid():N}.assetbundle");
                using (var tempFileStream = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileHelper.StreamBufferSize, FileOptions.SequentialScan))
                {
                    stream.Seek(0, SeekOrigin.Begin);
                    stream.CopyTo(tempFileStream, FileHelper.StreamBufferSize);
                }

                pendingBundle = new PendingBundle(tempFilePath, originalHash, deleteSourceAfterCaching: true);
            }

            EnqueueReservedBundle(pendingBundle);
            queued = true;
            return false;
        }
        finally
        {
            if (!queued)
            {
                lock (m_QueueLock)
                {
                    m_InFlightHashes.Remove(originalHash);
                }

                if (tempFilePath != null)
                {
                    FileHelper.TryDeleteFile(tempFilePath, out _);
                }
            }
        }
    }

    private CacheLookupResult TryResolveExistingCache(string originalHash, out string? cachedPath)
    {
        cachedPath = null;

        if (!m_MetadataStore.TryGetAndTouch(originalHash, out var shouldSkipCaching))
        {
            return CacheLookupResult.Miss;
        }

        if (shouldSkipCaching)
        {
            return CacheLookupResult.Skip;
        }

        var cachedBundleFileName = originalHash + ".assetbundle";
        var cacheFilePath = Path.Combine(m_CachePath, cachedBundleFileName);
        if (!File.Exists(cacheFilePath))
        {
            RuntimeHooks.Logger.LogWarning($"Cached bundle is missing: \"{cacheFilePath}\"");
            m_MetadataStore.Delete(originalHash);
            return CacheLookupResult.Miss;
        }

        bool isValidCache;
        using (var cacheStream = new FileStream(cacheFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            isValidCache = BundleHelper.HasSupportedUnityFsHeader(cacheStream);
        }

        if (!isValidCache)
        {
            RuntimeHooks.Logger.LogWarning($"Cached bundle is invalid: \"{cacheFilePath}\"");
            m_MetadataStore.Delete(originalHash);
            FileHelper.TryDeleteFile(cacheFilePath, out _);
            return CacheLookupResult.Miss;
        }

        RuntimeHooks.Logger.LogDebug($"Using cached asset bundle \"{cachedBundleFileName}\" for hash \"{originalHash}\".");
        cachedPath = cacheFilePath;
        return CacheLookupResult.Cached;
    }

    private void EnqueueReservedBundle(PendingBundle bundle)
    {
        RuntimeHooks.Logger.LogInfo($"Queueing asset bundle cache creation for \"{Path.GetFileName(bundle.SourcePath)}\" (hash \"{bundle.OriginalHash}\").");

        lock (m_QueueLock)
        {
            m_PendingBundles.Enqueue(bundle);

            if (m_IsProcessingQueue)
            {
                return;
            }

            m_IsProcessingQueue = true;
            try
            {
                AsyncHelper.Schedule(ProcessQueueAsync);
            }
            catch
            {
                m_IsProcessingQueue = false;
                m_PendingBundles.Dequeue();
                throw;
            }
        }
    }

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            PendingBundle bundle;
            lock (m_QueueLock)
            {
                if (m_PendingBundles.Count == 0)
                {
                    m_IsProcessingQueue = false;
                    return;
                }

                bundle = m_PendingBundles.Dequeue();
            }

            await CacheBundleAsync(bundle);
        }
    }

    private async Task CacheBundleAsync(PendingBundle bundle)
    {
        var outputFileName = bundle.OriginalHash + ".assetbundle";
        var outputPath = Path.Combine(m_CachePath, outputFileName);
        try
        {
            await FileHelper.WaitUntilReadableAsync(bundle.SourcePath, 5);

            if (AreSamePath(bundle.SourcePath, outputPath))
            {
                RuntimeHooks.Logger.LogWarning($"Skipping cache creation because source and output paths are identical: \"{outputPath}\"");
                return;
            }

            if (!DriveHelper.HasDriveSpaceOnPath(m_CachePath, m_MinimumFreeDiskSpaceGb))
            {
                RuntimeHooks.Logger.LogWarning($"Skipping cache creation because free space is below {m_MinimumFreeDiskSpaceGb} GB.");
                return;
            }

            FileHelper.TryDeleteFile(outputPath, out _);

            await AsyncHelper.SwitchToMainThread();
            var recompressOperation = AssetBundle.RecompressAssetBundleAsync(
                bundle.SourcePath,
                outputPath,
                BuildCompression.LZ4Runtime,
                0,
                ThreadPriority.Normal);

            await recompressOperation.WaitCompletionAsync();

            var result = recompressOperation.result;
            var success = recompressOperation.success;
            var details = recompressOperation.humanReadableResult;

            await AsyncHelper.SwitchToThreadPool();

            if (!success || result != AssetBundleLoadResult.Success || !File.Exists(outputPath))
            {
                RuntimeHooks.Logger.LogWarning($"Failed to cache asset bundle \"{bundle.SourcePath}\". Result: {result}, {details}");
                FileHelper.TryDeleteFile(outputPath, out _);
                return;
            }

            var cachedHash = HashingHelper.ComputeHash(outputPath);
            if (string.Equals(cachedHash, bundle.OriginalHash, StringComparison.OrdinalIgnoreCase))
            {
                RuntimeHooks.Logger.LogInfo($"Asset bundle \"{Path.GetFileName(bundle.SourcePath)}\" (hash \"{bundle.OriginalHash}\") did not benefit from recompression. Marking it to skip future caching.");
                m_MetadataStore.SaveSkipped(bundle.OriginalHash);
                FileHelper.TryDeleteFile(outputPath, out _);
                return;
            }

            m_MetadataStore.SaveCached(bundle.OriginalHash);
            RuntimeHooks.Logger.LogInfo($"Cached asset bundle \"{Path.GetFileName(bundle.SourcePath)}\" (hash \"{bundle.OriginalHash}\") as \"{outputFileName}\".");
        }
        catch (Exception ex)
        {
            RuntimeHooks.Logger.LogError($"Failed to cache asset bundle \"{bundle.SourcePath}\".{Environment.NewLine}{ex}");
            FileHelper.TryDeleteFile(outputPath, out _);
        }
        finally
        {
            lock (m_QueueLock)
            {
                m_InFlightHashes.Remove(bundle.OriginalHash);
            }

            if (bundle.DeleteSourceAfterCaching)
            {
                FileHelper.TryDeleteFile(bundle.SourcePath, out _);
            }
        }
    }

    private void DeleteTemporaryFiles()
    {
        foreach (var tempFile in Directory.EnumerateFiles(m_TempPath, "*.assetbundle", SearchOption.TopDirectoryOnly))
        {
            FileHelper.TryDeleteFile(tempFile, out _);
        }
    }

    private static bool AreSamePath(string firstPath, string secondPath)
    {
        var comparison = Path.DirectorySeparatorChar == '\\' || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(firstPath),
            Path.GetFullPath(secondPath),
            comparison);
    }

    private readonly struct PendingBundle
    {
        public PendingBundle(string sourcePath, string originalHash, bool deleteSourceAfterCaching)
        {
            SourcePath = sourcePath;
            OriginalHash = originalHash;
            DeleteSourceAfterCaching = deleteSourceAfterCaching;
        }

        public string SourcePath { get; }
        public string OriginalHash { get; }
        public bool DeleteSourceAfterCaching { get; }
    }
}
