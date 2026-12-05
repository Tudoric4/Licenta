using System.Buffers.Binary;
using Licenta.Core.Dataset;

namespace Licenta.Core.Inspection;

/// <summary>
/// Cheap check of a stored picture (working copy or defect map) before any decoder sees it: a
/// file read from the data folder is not trusted to be what the application wrote (a copied
/// folder, a replaced file). Only the header is read; nothing is decoded.
/// </summary>
public static class StoredPng
{
    private const int Size = DatasetRules.WorkSize;
    private const int HeaderLength = 8 + 4 + 4 + 13;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> HeaderChunkType => "IHDR"u8;

    /// <summary>
    /// True for a PNG of at most <paramref name="maxBytes"/> bytes that starts with the PNG signature
    /// and an IHDR chunk of 512×512 pixels with 8 bits per channel.
    /// </summary>
    public static bool IsWorkSized(ReadOnlySpan<byte> png, long maxBytes)
    {
        if (png.Length < HeaderLength || png.Length > maxBytes)
        {
            return false;
        }

        return png[..8].SequenceEqual(Signature)
            && BinaryPrimitives.ReadUInt32BigEndian(png[8..12]) == 13
            && png[12..16].SequenceEqual(HeaderChunkType)
            && BinaryPrimitives.ReadUInt32BigEndian(png[16..20]) == Size
            && BinaryPrimitives.ReadUInt32BigEndian(png[20..24]) == Size
            && png[24] == 8;
    }
}
