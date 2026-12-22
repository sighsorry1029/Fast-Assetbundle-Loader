using System;
using System.IO;

namespace FastAssetBundleLoader.Helpers;

internal sealed class VanillaBundlePath
{
    private readonly string? m_BundleDirectory;

    public VanillaBundlePath(string streamingAssetsPath)
    {
        if (!string.IsNullOrWhiteSpace(streamingAssetsPath) && Path.IsPathFullyQualified(streamingAssetsPath))
        {
            m_BundleDirectory = Path.GetFullPath(Path.Combine(streamingAssetsPath, "SoftRef", "Bundles"));
        }
    }

    public bool Contains(string path)
    {
        if (m_BundleDirectory == null || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return Path.GetFileName(fullPath).Length != 0 &&
                   string.Equals(Path.GetDirectoryName(fullPath), m_BundleDirectory, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException)
        {
            return false;
        }
    }
}
