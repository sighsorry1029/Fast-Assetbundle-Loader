using System;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;

namespace FastAssetBundleLoader.Configuration;

internal static class PatcherSettings
{
    private const string ConfigFileName = "sighsorry.fast_asset_bundle_loader.cfg";
    private static bool s_Initialized;
    private static ConfigEntry<bool> s_AssetBundleCacheEnabled = null!;
    private static ConfigEntry<string> s_CacheDirectory = null!;
    private static ConfigEntry<int> s_MinimumFreeDiskSpaceGb = null!;
    private static ConfigEntry<int> s_CacheRetentionDays = null!;

    public static bool AssetBundleCacheEnabled => s_AssetBundleCacheEnabled.Value;

    public static string CachePath
    {
        get
        {
            var configuredPath = (s_CacheDirectory.Value ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(configuredPath))
            {
                configuredPath = "ValheimFasterLoadAssetBundles";
            }

            if (Path.IsPathRooted(configuredPath))
            {
                return Path.GetFullPath(configuredPath);
            }

            var cacheRoot = Path.GetFullPath(Paths.CachePath);
            var cachePath = Path.GetFullPath(Path.Combine(cacheRoot, configuredPath));
            if (!IsSameOrChildPath(cacheRoot, cachePath))
            {
                throw new InvalidOperationException($"Relative cache path must stay under BepInEx/cache: {configuredPath}");
            }

            return cachePath;
        }
    }

    public static int MinimumFreeDiskSpaceGb => Math.Max(0, s_MinimumFreeDiskSpaceGb.Value);
    public static int CacheRetentionDays => Math.Max(0, s_CacheRetentionDays.Value);

    public static void Initialize()
    {
        if (s_Initialized)
        {
            return;
        }

        var config = new ConfigFile(Path.Combine(Paths.ConfigPath, ConfigFileName), true);
        s_AssetBundleCacheEnabled = config.Bind("General", "Enabled", true, "Enable reusable LZ4 cache redirects for UnityFS asset bundles.");
        s_CacheDirectory = config.Bind("General", "CacheDirectory", "ValheimFasterLoadAssetBundles", "Relative path under BepInEx/cache or an absolute path.");
        s_MinimumFreeDiskSpaceGb = config.Bind("Cache", "MinimumFreeDiskSpaceGb", 10, "Skip creating new cache entries when the drive has less free space than this.");
        s_CacheRetentionDays = config.Bind("Cache", "RetentionDays", 0, "Delete cached bundles that have not been reused for this many days. Set to 0 to disable cleanup.");
        s_Initialized = true;
    }

    private static bool IsSameOrChildPath(string parentPath, string candidatePath)
    {
        var comparison = Path.DirectorySeparatorChar == '\\' || RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(parentPath, candidatePath, comparison))
        {
            return true;
        }

        var parentPrefix = parentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                           Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(parentPrefix, comparison);
    }
}
