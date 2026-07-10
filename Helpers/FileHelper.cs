using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Tasks;

namespace FastAssetBundleLoader.Helpers;

internal static class FileHelper
{
    public const long Gigabyte = 1024L * 1024L * 1024L;
    public const int StreamBufferSize = 1024 * 1024;

    public static bool TryDeleteFile(string path, [NotNullWhen(false)] out Exception? exception)
    {
        try
        {
            File.Delete(path);

            exception = null;
            return true;
        }
        catch (Exception ex)
        {
            exception = ex;
            return false;
        }
    }

    public static async Task WaitUntilReadableAsync(string path, int maxAttempts)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return;
            }
            catch (IOException) when (attempt + 1 < maxAttempts)
            {
                await Task.Delay(500);
            }
        }
    }
}
