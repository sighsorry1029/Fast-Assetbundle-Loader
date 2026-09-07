using System;
using System.Buffers.Binary;
using System.IO;

namespace FastAssetBundleLoader.Helpers;

internal static class BundleHelper
{
    private const int MinimumUnityFsFormatVersion = 6;
    private const int MaxCStringLength = 256;

    public static bool HasSupportedUnityFsHeader(Stream stream)
    {
        try
        {
            stream.Seek(0, SeekOrigin.Begin);

            if (!ReadSignature(stream))
            {
                return false;
            }

            Span<byte> formatBuffer = stackalloc byte[4];
            if (!ReadExactly(stream, formatBuffer) ||
                BinaryPrimitives.ReadInt32BigEndian(formatBuffer) < MinimumUnityFsFormatVersion ||
                !SkipCString(stream) ||
                !SkipCString(stream))
            {
                return false;
            }

            Span<byte> headerBuffer = stackalloc byte[20];
            if (!ReadExactly(stream, headerBuffer))
            {
                return false;
            }

            var bundleSize = BinaryPrimitives.ReadInt64BigEndian(headerBuffer);
            var compressedBlocksInfoSize = BinaryPrimitives.ReadInt32BigEndian(headerBuffer.Slice(8));
            var uncompressedBlocksInfoSize = BinaryPrimitives.ReadInt32BigEndian(headerBuffer.Slice(12));
            if (bundleSize < stream.Position ||
                compressedBlocksInfoSize <= 0 ||
                uncompressedBlocksInfoSize <= 0 ||
                compressedBlocksInfoSize > bundleSize - stream.Position ||
                (stream.CanSeek && bundleSize > stream.Length))
            {
                return false;
            }

            // Header flags describe the blocks-info table compression, not the
            // bundle data blocks. Recompress once and let the output hash decide
            // whether future attempts should be skipped.
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ReadSignature(Stream stream)
    {
        const string signature = "UnityFS";
        foreach (var character in signature)
        {
            if (stream.ReadByte() != character)
            {
                return false;
            }
        }

        return stream.ReadByte() == 0;
    }

    private static bool SkipCString(Stream stream)
    {
        for (var index = 0; index < MaxCStringLength; index++)
        {
            var value = stream.ReadByte();
            if (value < 0)
            {
                return false;
            }

            if (value == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        var bytesRead = 0;
        while (bytesRead < buffer.Length)
        {
            var count = stream.Read(buffer.Slice(bytesRead));
            if (count <= 0)
            {
                return false;
            }

            bytesRead += count;
        }

        return true;
    }
}
