using System.Buffers.Binary;
using Licenta.Core.Inspection;

namespace Licenta.Tests.Inspection;

public sealed class StoredPngTests
{
    private const long Limit = 8 * 1024 * 1024;

    /// <summary>The first 33 bytes of a PNG (signature, IHDR) followed by <paramref name="extra"/> bytes of anything.</summary>
    internal static byte[] Png(uint width = 512, uint height = 512, byte depth = 8, int extra = 16)
    {
        var bytes = new byte[8 + 4 + 4 + 13 + 4 + extra];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 13);
        "IHDR"u8.CopyTo(bytes.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        bytes[24] = depth;
        return bytes;
    }

    [Fact]
    public void A_512_by_512_8_bit_png_header_is_accepted()
    {
        Assert.True(StoredPng.IsWorkSized(Png(), Limit));
    }

    [Theory]
    [InlineData(511u, 512u, (byte)8)]
    [InlineData(512u, 513u, (byte)8)]
    [InlineData(512u, 512u, (byte)16)]
    [InlineData(512u, 512u, (byte)1)]
    [InlineData(uint.MaxValue, uint.MaxValue, (byte)8)]
    public void Another_size_or_depth_is_refused(uint width, uint height, byte depth)
    {
        Assert.False(StoredPng.IsWorkSized(Png(width, height, depth), Limit));
    }

    [Fact]
    public void Anything_that_is_not_a_png_header_is_refused()
    {
        Assert.False(StoredPng.IsWorkSized([], Limit));
        Assert.False(StoredPng.IsWorkSized([1, 2], Limit));
        Assert.False(StoredPng.IsWorkSized(Png().AsSpan(0, 24), Limit));

        var wrongSignature = Png();
        wrongSignature[1] = (byte)'X';
        Assert.False(StoredPng.IsWorkSized(wrongSignature, Limit));

        var wrongChunk = Png();
        wrongChunk[12] = (byte)'X';
        Assert.False(StoredPng.IsWorkSized(wrongChunk, Limit));

        var wrongLength = Png();
        wrongLength[11] = 14;
        Assert.False(StoredPng.IsWorkSized(wrongLength, Limit));

        Assert.False(StoredPng.IsWorkSized("GIF89a"u8.ToArray().Concat(new byte[64]).ToArray(), Limit));
    }

    [Fact]
    public void A_file_over_the_limit_is_refused_whatever_its_header()
    {
        var png = Png(extra: 100);

        Assert.True(StoredPng.IsWorkSized(png, png.Length));
        Assert.False(StoredPng.IsWorkSized(png, png.Length - 1));
    }
}
