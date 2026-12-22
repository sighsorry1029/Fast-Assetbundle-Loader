using System;
using System.IO;
using System.Threading;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using FastAssetBundleLoader.Configuration;
using FastAssetBundleLoader.Helpers;
using FastAssetBundleLoader.Managers;

namespace FastAssetBundleLoader;

[HarmonyPatch]
internal static class RuntimeHooks
{
    private static int s_InitializationStarted;
    // Keep ownership until the OS closes the handle at process exit. Releasing it
    // in a ProcessExit callback could race metadata flushing or queued cache work.
    private static FileStream? s_CacheLock;
    private static VanillaBundlePath? s_VanillaBundles;
    [ThreadStatic]
    private static bool s_IsLoadingCachedBundle;

    internal static ManualLogSource Logger { get; private set; } = null!;
    internal static AssetBundleCacheManager CacheManager { get; private set; } = null!;

    [HarmonyPatch(typeof(Chainloader), nameof(Chainloader.Initialize))]
    [HarmonyPostfix]
    private static void ChainloaderInitialized()
    {
        if (Interlocked.Exchange(ref s_InitializationStarted, 1) != 0)
        {
            return;
        }

        try
        {
            Logger = BepInEx.Logging.Logger.CreateLogSource("FastAssetBundleLoader");
            PatcherSettings.Initialize();

            if (!PatcherSettings.AssetBundleCacheEnabled)
            {
                Logger.LogInfo("Asset bundle cache is disabled via config.");
                return;
            }

            AsyncHelper.InitializeMainThreadContext();

            var cachePath = PatcherSettings.CachePath;
            Directory.CreateDirectory(cachePath);

            s_CacheLock = TryAcquireCacheLock(cachePath);
            if (s_CacheLock == null)
            {
                return;
            }

            var metadataStore = new MetadataStore(
                Path.Combine(cachePath, "metadata.tsv"),
                cachePath,
                PatcherSettings.CacheRetentionDays);

            CacheManager = new AssetBundleCacheManager(
                cachePath,
                metadataStore,
                PatcherSettings.MinimumFreeDiskSpaceGb);

            // Capture Unity's path once on the main thread, before any file prefix runs.
            try
            {
                s_VanillaBundles = new VanillaBundlePath(Application.streamingAssetsPath);
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Could not locate vanilla bundles. Using normal cache inspection. {ex.Message}");
            }

            InstallAssetBundleHooks();

            Logger.LogInfo($"Shared asset bundle cache ready at \"{cachePath}\".");
        }
        catch (Exception ex)
        {
            try
            {
                Logger?.LogError($"Failed to initialize asset bundle cache.{Environment.NewLine}{ex}");
            }
            catch
            {
                // Optional cache initialization must never break the chainloader.
            }
        }
    }

    private static FileStream? TryAcquireCacheLock(string cachePath)
    {
        try
        {
            // Do not delete the lock file: ownership is the open handle, not its presence.
            return new FileStream(Path.Combine(cachePath, ".cache.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            Logger.LogWarning($"Shared cache is busy or unavailable at \"{cachePath}\". This instance will load original bundles without caching. {ex.Message}");
            return null;
        }
    }

    private static void InstallAssetBundleHooks()
    {
        var thisType = typeof(RuntimeHooks);
        var harmony = FastAssetBundleLoaderPatcher.Harmony;
        var allBinding = AccessTools.all;
        var assetBundleType = typeof(AssetBundle);

        var loadFromFilePrefix = new HarmonyMethod(thisType.GetMethod(nameof(RedirectLoadFromFile), allBinding));
        var loadFromFileWithOffsetPrefix = new HarmonyMethod(thisType.GetMethod(nameof(RedirectLoadFromFileWithOffset), allBinding));
        foreach (var methodName in new[] { nameof(AssetBundle.LoadFromFile), nameof(AssetBundle.LoadFromFileAsync) })
        {
            harmony.Patch(AccessTools.Method(assetBundleType, methodName, new[] { typeof(string) }), prefix: loadFromFilePrefix);
            harmony.Patch(AccessTools.Method(assetBundleType, methodName, new[] { typeof(string), typeof(uint) }), prefix: loadFromFilePrefix);
            harmony.Patch(AccessTools.Method(assetBundleType, methodName, new[] { typeof(string), typeof(uint), typeof(ulong) }), prefix: loadFromFileWithOffsetPrefix);
        }

        harmony.Patch(
            AccessTools.Method(assetBundleType, "LoadFromStreamInternal"),
            prefix: new HarmonyMethod(thisType.GetMethod(nameof(RedirectLoadFromStream), allBinding)));

        harmony.Patch(
            AccessTools.Method(assetBundleType, "LoadFromStreamAsyncInternal"),
            prefix: new HarmonyMethod(thisType.GetMethod(nameof(RedirectLoadFromStreamAsync), allBinding)));

        harmony.Patch(
            AccessTools.Method(assetBundleType, "LoadFromMemory_Internal"),
            prefix: new HarmonyMethod(thisType.GetMethod(nameof(RedirectLoadFromMemory), allBinding)));

        harmony.Patch(
            AccessTools.Method(assetBundleType, "LoadFromMemoryAsync_Internal"),
            prefix: new HarmonyMethod(thisType.GetMethod(nameof(RedirectLoadFromMemoryAsync), allBinding)));
    }

    private static void RedirectLoadFromFileWithOffset(ref string path, ulong offset, bool __runOriginal)
    {
        if (offset != 0)
        {
            return;
        }

        RedirectLoadFromFile(ref path, __runOriginal);
    }

    private static void RedirectLoadFromFile(ref string path, bool __runOriginal)
    {
        // Match stream/memory hooks: an earlier replacement must not trigger cache work.
        if (!__runOriginal || s_IsLoadingCachedBundle || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (s_VanillaBundles?.Contains(path) == true)
            {
                return;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                FileHelper.StreamBufferSize,
                FileOptions.SequentialScan);

            if (CacheManager.TryGetCachedPathOrQueue(stream, out var cachedPath))
            {
                path = cachedPath;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to inspect asset bundle \"{path}\".{Environment.NewLine}{ex}");
        }
    }

    private static bool RedirectLoadFromStream(Stream stream, uint crc, bool __runOriginal, ref AssetBundle? __result)
    {
        // HarmonyX still runs later prefixes after another mod replaces the result.
        if (!__runOriginal)
        {
            return false;
        }

        if (crc != 0)
        {
            return true;
        }

        if (TryResolveCachedPath(stream, out var cachedPath))
        {
            var assetBundle = LoadCachedBundle(cachedPath);
            if (assetBundle is not null)
            {
                __result = assetBundle;
                return false;
            }
        }

        return true;
    }

    private static bool RedirectLoadFromStreamAsync(Stream stream, uint crc, bool __runOriginal, ref AssetBundleCreateRequest? __result)
    {
        if (!__runOriginal)
        {
            return false;
        }

        if (crc != 0)
        {
            return true;
        }

        if (TryResolveCachedPath(stream, out var cachedPath))
        {
            var request = LoadCachedBundleAsync(cachedPath);
            if (request != null)
            {
                __result = request;
                return false;
            }
        }

        return true;
    }

    private static bool RedirectLoadFromMemory(byte[] binary, uint crc, bool __runOriginal, ref AssetBundle? __result)
    {
        if (!__runOriginal)
        {
            return false;
        }

        if (crc != 0)
        {
            return true;
        }

        if (TryResolveCachedPath(binary, out var cachedPath))
        {
            var assetBundle = LoadCachedBundle(cachedPath);
            if (assetBundle is not null)
            {
                __result = assetBundle;
                return false;
            }
        }

        return true;
    }

    private static bool RedirectLoadFromMemoryAsync(byte[] binary, uint crc, bool __runOriginal, ref AssetBundleCreateRequest? __result)
    {
        if (!__runOriginal)
        {
            return false;
        }

        if (crc != 0)
        {
            return true;
        }

        if (TryResolveCachedPath(binary, out var cachedPath))
        {
            var request = LoadCachedBundleAsync(cachedPath);
            if (request != null)
            {
                __result = request;
                return false;
            }
        }

        return true;
    }

    private static AssetBundle? LoadCachedBundle(string cachedPath)
    {
        try
        {
            AssetBundle assetBundle;
            s_IsLoadingCachedBundle = true;
            try
            {
                assetBundle = AssetBundle.LoadFromFile(cachedPath);
            }
            finally
            {
                s_IsLoadingCachedBundle = false;
            }

            // Keep Unity's destroyed-object check inside the original fallback boundary.
            return assetBundle != null ? assetBundle : null;
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to load cached asset bundle \"{cachedPath}\".{Environment.NewLine}{ex}");
            return null;
        }
    }

    private static AssetBundleCreateRequest? LoadCachedBundleAsync(string cachedPath)
    {
        try
        {
            s_IsLoadingCachedBundle = true;
            try
            {
                return AssetBundle.LoadFromFileAsync(cachedPath);
            }
            finally
            {
                s_IsLoadingCachedBundle = false;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to load cached asset bundle \"{cachedPath}\" asynchronously.{Environment.NewLine}{ex}");
            return null;
        }
    }

    private static bool TryResolveCachedPath(Stream stream, out string cachedPath)
    {
        cachedPath = string.Empty;

        long previousPosition;
        try
        {
            if (!stream.CanSeek || (stream is FileStream file && s_VanillaBundles?.Contains(file.Name) == true))
            {
                return false;
            }

            previousPosition = stream.Position;
            if (previousPosition != 0)
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to inspect asset bundle stream position.{Environment.NewLine}{ex}");
            return false;
        }

        bool resolved;
        try
        {
            resolved = CacheManager.TryGetCachedPathOrQueue(stream, out cachedPath);
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to process asset bundle stream.{Environment.NewLine}{ex}");
            resolved = false;
        }

        try
        {
            stream.Position = previousPosition;
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to restore asset bundle stream position.{Environment.NewLine}{ex}");
            return resolved;
        }

        return resolved;
    }

    private static bool TryResolveCachedPath(byte[] binary, out string cachedPath)
    {
        cachedPath = string.Empty;

        try
        {
            return CacheManager.TryGetCachedPathOrQueue(binary, out cachedPath);
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to process asset bundle bytes.{Environment.NewLine}{ex}");
            return false;
        }
    }
}
