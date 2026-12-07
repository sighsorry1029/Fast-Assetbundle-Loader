using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace FastAssetBundleLoader.Configuration;

internal static class PatcherSettings
{
    private const string ConfigFileName = "sighsorry.fast_asset_bundle_loader.cfg";
    private const string CacheSchemaVersion = "v1";
    private static bool s_Initialized;
    private static ConfigEntry<bool> s_AssetBundleCacheEnabled = null!;
    private static ConfigEntry<string> s_CacheRootDirectory = null!;
    private static ConfigEntry<int> s_MinimumFreeDiskSpaceGb = null!;
    private static ConfigEntry<int> s_CacheRetentionDays = null!;

    public static bool AssetBundleCacheEnabled => s_AssetBundleCacheEnabled.Value;

    public static string CachePath
    {
        get
        {
            var cacheRoot = (s_CacheRootDirectory.Value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cacheRoot))
            {
                cacheRoot = Application.persistentDataPath;
            }

            if (string.IsNullOrWhiteSpace(cacheRoot) || !Path.IsPathFullyQualified(cacheRoot))
            {
                throw new InvalidOperationException("The cache root must be an absolute path. Set CacheRootDirectory or use a valid Unity persistent data path.");
            }

            return Path.GetFullPath(Path.Combine(cacheRoot, "FastAssetBundleLoader", "cache", CacheSchemaVersion));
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
        s_CacheRootDirectory = config.Bind("General", "CacheRootDirectory", "", "Absolute storage root, or empty to use Unity's persistent data path. FastAssetBundleLoader/cache/v1 is created below this root. Use the same root across profiles to share cache files.");
        s_MinimumFreeDiskSpaceGb = config.Bind("Cache", "MinimumFreeDiskSpaceGb", 10, "Skip creating new cache entries when the drive has less free space than this.");
        s_CacheRetentionDays = config.Bind("Cache", "RetentionDays", 60, "Delete cached bundles unused for this many days. Set to 0 to disable age cleanup in this profile. Profiles sharing a cache should use the same retention period. Any of them can expire shared entries.");
        s_Initialized = true;
    }
}
