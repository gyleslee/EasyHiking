using System.Buffers.Binary;

namespace HikingGuide.Infrastructure.TrackFiles;

public static class ProjectImageInspector
{
    internal static bool IsImageExtension(string extension) =>
        extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".tif" or ".tiff";

    public static bool TryInspect(byte[] bytes, out string mime, out string extension, out int width, out int height)
    {
        mime = extension = "";
        width = height = 0;
        if (bytes.Length >= 33 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) &&
            bytes.AsSpan(bytes.Length - 12, 8).SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68 }))
        {
            var w = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
            var h = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
            if (w is > 0 and <= 50000 && h is > 0 and <= 50000)
            { mime = "image/png"; extension = ".png"; width = (int)w; height = (int)h; return true; }
        }
        if (bytes.Length > 8 && bytes[0] == 0xff && bytes[1] == 0xd8 &&
            bytes[^2] == 0xff && bytes[^1] == 0xd9)
        {
            for (var offset = 2; offset + 9 < bytes.Length;)
            {
                if (bytes[offset] != 0xff) break;
                var marker = bytes[offset + 1];
                if (marker is 0xd8 or 0xd9 || marker is >= 0xd0 and <= 0xd7) { offset += 2; continue; }
                if (marker == 0xda) break;
                var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 2, 2));
                if (length < 2 || offset + 2 + length > bytes.Length) break;
                if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3)
                {
                    height = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 5, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 7, 2));
                    if (width > 0 && height > 0)
                    { mime = "image/jpeg"; extension = ".jpg"; return true; }
                }
                offset += 2 + length;
            }
        }
        if (bytes.Length >= 30 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
            bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)) + 8 == bytes.Length)
        {
            var tag = bytes.AsSpan(12, 4);
            if (tag.SequenceEqual("VP8X"u8))
            {
                width = 1 + bytes[24] + (bytes[25] << 8) + (bytes[26] << 16);
                height = 1 + bytes[27] + (bytes[28] << 8) + (bytes[29] << 16);
            }
            else if (tag.SequenceEqual("VP8 "u8) && bytes.Length >= 30)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(26, 2)) & 0x3fff;
                height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(28, 2)) & 0x3fff;
            }
            else if (tag.SequenceEqual("VP8L"u8) && bytes.Length >= 25)
            {
                width = 1 + (((bytes[22] & 0x3f) << 8) | bytes[21]);
                height = 1 + (((bytes[24] & 0xf) << 10) | (bytes[23] << 2) | ((bytes[22] & 0xc0) >> 6));
            }
            if (width is > 0 and <= 50000 && height is > 0 and <= 50000)
            { mime = "image/webp"; extension = ".webp"; return true; }
        }
        if (bytes.Length >= 14 && (bytes.AsSpan(0, 6).SequenceEqual("GIF87a"u8) ||
                                  bytes.AsSpan(0, 6).SequenceEqual("GIF89a"u8)))
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8, 2));
            mime = "image/gif"; extension = ".gif";
        }
        else if (bytes.Length >= 26 && bytes.AsSpan(0, 2).SequenceEqual("BM"u8))
        {
            var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(14, 4));
            if (headerSize == 12)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(18, 2));
                height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(20, 2));
            }
            else if (headerSize >= 40 && headerSize <= bytes.Length - 14)
            {
                width = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(18, 4));
                var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(22, 4));
                height = signedHeight == int.MinValue ? 0 : Math.Abs(signedHeight);
            }
            mime = "image/bmp"; extension = ".bmp";
        }
        else if (TryReadTiffSize(bytes, out width, out height))
        { mime = "image/tiff"; extension = ".tiff"; }

        if (mime.Length > 0 && width is > 0 and <= 50000 && height is > 0 and <= 50000) return true;
        mime = extension = "";
        width = height = 0;
        return false;
    }

    private static bool TryReadTiffSize(byte[] bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 8) return false;
        bool littleEndian = bytes.AsSpan(0, 4).SequenceEqual(new byte[] { 73, 73, 42, 0 });
        if (!littleEndian && !bytes.AsSpan(0, 4).SequenceEqual(new byte[] { 77, 77, 0, 42 })) return false;
        ushort Read16(int offset) => littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2)) :
            BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
        uint Read32(int offset) => littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)) :
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
        var directory = Read32(4);
        if (directory < 8 || directory > bytes.Length - 2) return false;
        var count = Read16((int)directory);
        var first = (int)directory + 2;
        if (count > (bytes.Length - first) / 12) return false;
        for (var index = 0; index < count; index++)
        {
            var offset = first + index * 12;
            var tag = Read16(offset);
            if (tag is not (256 or 257) || Read32(offset + 4) != 1) continue;
            var dimension = Read16(offset + 2) switch
            {
                3 => Read16(offset + 8),
                4 => Read32(offset + 8),
                _ => 0u
            };
            if (dimension is 0 or > 50000) return false;
            if (tag == 256) width = (int)dimension;
            else height = (int)dimension;
        }
        return width > 0 && height > 0;
    }
}
