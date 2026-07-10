using System;
using System.IO;
using System.Linq;

namespace FastAssetBundleLoader.Helpers;

internal static class DriveHelper
{
    private static readonly bool IgnoreDriveSpaceChecks = Environment.GetCommandLineArgs()
        .Contains("--ignore-space-check", StringComparer.OrdinalIgnoreCase);

    public static bool HasDriveSpaceOnPath(string path, long requiredGigabytes)
    {
        if (requiredGigabytes <= 0 || IgnoreDriveSpaceChecks)
        {
            return true;
        }

        var rootPath = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return true;
        }

        var driveInfo = new DriveInfo(rootPath);
        return driveInfo.AvailableFreeSpace >= requiredGigabytes * FileHelper.Gigabyte;
    }
}
