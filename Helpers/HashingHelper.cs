using System;
using System.IO;
using System.Security.Cryptography;

namespace FastAssetBundleLoader.Helpers;

internal static class HashingHelper
{
    public static string ComputeHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileHelper.StreamBufferSize, FileOptions.SequentialScan);
        return ComputeHash(stream);
    }

    public static string ComputeHash(Stream stream)
    {
        stream.Seek(0, SeekOrigin.Begin);

        using var md5 = MD5.Create();
        var hash = md5.ComputeHash(stream);

        Span<char> characters = stackalloc char[hash.Length * 2];
        for (var index = 0; index < hash.Length; index++)
        {
            var value = hash[index];
            characters[index * 2] = GetHexCharacter(value >> 4);
            characters[(index * 2) + 1] = GetHexCharacter(value & 0xF);
        }

        return characters.ToString();
    }

    private static char GetHexCharacter(int value)
    {
        return (char)(value < 10 ? ('0' + value) : ('A' + value - 10));
    }
}
