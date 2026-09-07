using System.Buffers.Binary;
using System.Text;
using FastAssetBundleLoader.Helpers;
using Xunit;

namespace FastAssetBundleLoader.Tests;

public sealed class BundleAndHashTests
{
    [Theory]
    [InlineData(6, 0)]
    [InlineData(7, 1)]
    [InlineData(8, 2)]
    [InlineData(8, 3)]
    [InlineData(8, 0x83)]
    public void AcceptsSupportedHeadersWithoutInferringDataCompression(int version, int flags)
    {
        var (bytes, _) = CreateHeader(version, flags);
        using var stream = new MemoryStream(bytes);

        Assert.True(BundleHelper.HasSupportedUnityFsHeader(stream));
    }

    [Fact]
    public void AcceptsPartialReadsAndSeeksToTheHeaderStart()
    {
        var (bytes, _) = CreateHeader();
        using var stream = new ShortReadStream(bytes) { Position = 5 };

        Assert.True(BundleHelper.HasSupportedUnityFsHeader(stream));
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void RejectsEveryTruncatedPrefixOfAnOtherwiseValidBundle()
    {
        var (bytes, _) = CreateHeader();
        for (var length = 0; length < bytes.Length; length++)
        {
            using var stream = new ShortReadStream(bytes[..length]);
            Assert.False(BundleHelper.HasSupportedUnityFsHeader(stream));
        }
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("version")]
    [InlineData("size-before-header")]
    [InlineData("size-past-stream")]
    [InlineData("compressed-zero")]
    [InlineData("compressed-negative")]
    [InlineData("compressed-past-bundle")]
    [InlineData("uncompressed-zero")]
    [InlineData("uncompressed-negative")]
    public void RejectsInvalidHeaderBounds(string malformedField)
    {
        var (bytes, sizeOffset) = CreateHeader();
        switch (malformedField)
        {
            case "signature": bytes[0] = (byte)'X'; break;
            case "version": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), 5); break;
            case "size-before-header": BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(sizeOffset), sizeOffset + 19); break;
            case "size-past-stream": BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(sizeOffset), bytes.Length + 1); break;
            case "compressed-zero": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(sizeOffset + 8), 0); break;
            case "compressed-negative": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(sizeOffset + 8), -1); break;
            case "compressed-past-bundle": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(sizeOffset + 8), 9); break;
            case "uncompressed-zero": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(sizeOffset + 12), 0); break;
            case "uncompressed-negative": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(sizeOffset + 12), -1); break;
        }

        using var stream = new MemoryStream(bytes);
        Assert.False(BundleHelper.HasSupportedUnityFsHeader(stream));
    }

    [Fact]
    public void BoundsBlocksInfoAgainstDeclaredBundleSizeEvenWhenTheStreamHasTrailingBytes()
    {
        var (bytes, sizeOffset) = CreateHeader();
        // The physical stream has eight payload bytes, but the declared bundle has only four.
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(sizeOffset), bytes.Length - 4);
        using var stream = new MemoryStream(bytes);

        Assert.False(BundleHelper.HasSupportedUnityFsHeader(stream));
    }

    [Fact]
    public void EnforcesCStringLimitIncludingItsTerminator()
    {
        var (accepted, _) = CreateHeader(unityVersion: new string('v', 255));
        var (rejected, _) = CreateHeader(unityVersion: new string('v', 256));
        using var acceptedStream = new MemoryStream(accepted);
        using var rejectedStream = new MemoryStream(rejected);

        Assert.True(BundleHelper.HasSupportedUnityFsHeader(acceptedStream));
        Assert.False(BundleHelper.HasSupportedUnityFsHeader(rejectedStream));
    }

    [Fact]
    public void InspectionFailureReturnsFalse()
    {
        using var stream = new MemoryStream();
        stream.Dispose();

        Assert.False(BundleHelper.HasSupportedUnityFsHeader(stream));
    }

    [Theory]
    [InlineData("", "D41D8CD98F00B204E9800998ECF8427E")]
    [InlineData("abc", "900150983CD24FB0D6963F7D28E17F72")]
    [InlineData("message digest", "F96B697D7CB7938D525A2F31AAF161D0")]
    public void HashesWholeStreamFromAnyInitialPositionWithoutClosingIt(string input, string expected)
    {
        using var stream = new ShortReadStream(Encoding.ASCII.GetBytes(input));
        stream.Position = stream.Length;

        Assert.Equal(expected, HashingHelper.ComputeHash(stream));
        Assert.Equal(stream.Length, stream.Position);
        Assert.True(stream.CanRead);
        Assert.Equal(expected, HashingHelper.ComputeHash(stream));
    }

    [Fact]
    public void FileAndStreamHashContractsAgree()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "abc", new UTF8Encoding(false));
            Assert.Equal("900150983CD24FB0D6963F7D28E17F72", HashingHelper.ComputeHash(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Synthetic headers exercise bounds checking only; these are not loadable Unity bundles.
    private static (byte[] Bytes, int SizeOffset) CreateHeader(int version = 6, int flags = 0, string unityVersion = "2022.3")
    {
        var prefix = Encoding.ASCII.GetBytes("UnityFS\0").Concat(new byte[4])
            .Concat(Encoding.ASCII.GetBytes(unityVersion + "\0revision\0")).ToArray();
        var bytes = new byte[prefix.Length + 20 + 8];
        prefix.CopyTo(bytes, 0);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), version);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(prefix.Length), bytes.Length);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(prefix.Length + 8), 8);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(prefix.Length + 12), 16);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(prefix.Length + 16), flags);
        return (bytes, prefix.Length);
    }

    private sealed class ShortReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(2, buffer.Length)]);
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(2, count));
    }
}
