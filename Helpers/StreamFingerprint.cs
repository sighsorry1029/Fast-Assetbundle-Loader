using System;
using System.Buffers;
using System.IO;
using UnityEngine;

namespace FastAssetBundleLoader.Helpers;

internal static class StreamFingerprint
{
    // Append boundaries and the length seed are part of the stream-hashes-v1 format.
    private const int BlockSize = 256 * 1024;

    public static string? TryCompute(Stream stream)
    {
        // Only inspect in-memory BCL streams, including Mono's manifest resource stream.
        // Files and custom streams retain the single MD5 pass.
        if (!(stream is MemoryStream || stream is UnmanagedMemoryStream) ||
            stream.GetType().Assembly != typeof(MemoryStream).Assembly)
        {
            return null;
        }

        try
        {
            return Compute(stream);
        }
        catch (Exception ex)
        {
            RuntimeHooks.Logger.LogWarning($"Stream fingerprint unavailable. Using MD5. {ex.Message}");
            return null;
        }
    }

    private static string? Compute(Stream stream)
    {
        var remaining = stream.Length;
        var hash = new Hash128((ulong)remaining, 0);
        if (stream is MemoryStream memory && memory.TryGetBuffer(out var bytes))
        {
            for (var offset = 0; offset < bytes.Count;)
            {
                var count = Math.Min(BlockSize, bytes.Count - offset);
                hash.Append(bytes.Array!, bytes.Offset + offset, count);
                offset += count;
            }
        }
        else
        {
            stream.Seek(0, SeekOrigin.Begin);
            var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
            try
            {
                while (remaining > 0)
                {
                    var count = (int)Math.Min(BlockSize, remaining);
                    var filled = 0;
                    while (filled < count)
                    {
                        var read = stream.Read(buffer, filled, count - filled);
                        if (read == 0)
                        {
                            return null;
                        }

                        filled += read;
                    }

                    hash.Append(buffer, 0, count);
                    remaining -= count;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        return hash.isValid ? hash.ToString() : null;
    }
}
