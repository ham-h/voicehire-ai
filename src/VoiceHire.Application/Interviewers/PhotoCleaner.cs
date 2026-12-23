using System.Buffers.Binary;

namespace VoiceHire.Application.Interviewers;

public sealed record CleanPhoto(byte[] Bytes, string ContentType);

/// <summary>
/// Checks that an upload really is a JPEG or PNG and copies only the parts needed to draw it.
/// Everything else is left out: location, camera, comments, embedded previews and data added after the picture.
/// </summary>
public static class PhotoCleaner
{
    public const int MaxBytes = 3 * 1024 * 1024;
    public const int MinSide = 100;
    public const int MaxSide = 4096;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Whether the first bytes are those of a JPEG or PNG.</summary>
    public static bool LooksLikePhoto(ReadOnlySpan<byte> start) => IsPng(start) || IsJpeg(start);

    private static bool IsPng(ReadOnlySpan<byte> file) => file.StartsWith(PngSignature);
    private static bool IsJpeg(ReadOnlySpan<byte> file) => file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);

    public static CleanPhoto Clean(ReadOnlySpan<byte> file)
    {
        if (file.Length > MaxBytes) throw new ArgumentException($"The photo is too large. The limit is {MaxBytes / 1024 / 1024} MB.");
        if (IsPng(file)) return new(CleanPng(file), "image/png");
        if (IsJpeg(file)) return new(CleanJpeg(file), "image/jpeg");
        throw new ArgumentException("Upload a JPG or PNG photo.");
    }

    private static byte[] CleanPng(ReadOnlySpan<byte> file)
    {
        using var output = new MemoryStream(file.Length);
        output.Write(PngSignature);
        var sized = false;
        for (var i = PngSignature.Length; i + 12 <= file.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[i..]);
            if (length > file.Length - i - 12) break;
            var chunk = file.Slice(i, (int)length + 12);
            var type = chunk.Slice(4, 4);
            if (type.SequenceEqual("IHDR"u8) && length >= 8)
            {
                CheckSize(BinaryPrimitives.ReadUInt32BigEndian(chunk[8..]), BinaryPrimitives.ReadUInt32BigEndian(chunk[12..]));
                sized = true;
            }
            if (type.SequenceEqual("IHDR"u8) || type.SequenceEqual("PLTE"u8) || type.SequenceEqual("tRNS"u8) || type.SequenceEqual("IDAT"u8))
                output.Write(chunk);
            if (type.SequenceEqual("IEND"u8) && sized)
            {
                output.Write(chunk);
                return output.ToArray();
            }
            i += chunk.Length;
        }
        throw Damaged();
    }

    private static byte[] CleanJpeg(ReadOnlySpan<byte> file)
    {
        using var output = new MemoryStream(file.Length);
        output.Write(file[..2]);
        var sized = false;
        for (var i = 2; i + 4 <= file.Length;)
        {
            if (file[i] != 0xFF) break;
            var marker = file[i + 1];
            if (marker == 0xFF) { i++; continue; } // padding

            var length = BinaryPrimitives.ReadUInt16BigEndian(file[(i + 2)..]);
            if (length < 2 || i + 2 + length > file.Length) break;
            var segment = file.Slice(i, length + 2);
            i += segment.Length;

            // SOF markers carry the size. C4, C8 and CC share the range but mean something else.
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC) && length >= 7)
            {
                CheckSize(BinaryPrimitives.ReadUInt16BigEndian(segment[7..]), BinaryPrimitives.ReadUInt16BigEndian(segment[5..]));
                sized = true;
            }

            // APP0–APP15 and comments hold metadata. APP14 (Adobe) stays: it says how the colours are stored.
            if (marker is not ((>= 0xE0 and <= 0xEF and not 0xEE) or 0xFE)) output.Write(segment);
            if (marker != 0xDA) continue;

            // Picture data runs until the next real marker; FF00 and restart markers belong to it.
            var start = i;
            while (i + 1 < file.Length && !(file[i] == 0xFF && file[i + 1] is not (0x00 or (>= 0xD0 and <= 0xD7)))) i++;
            output.Write(file[start..i]);
            if (sized && i + 1 < file.Length && file[i + 1] == 0xD9)
            {
                output.Write((ReadOnlySpan<byte>)[0xFF, 0xD9]);
                return output.ToArray();
            }
        }
        throw Damaged();
    }

    private static void CheckSize(uint width, uint height)
    {
        if (width is < MinSide or > MaxSide || height is < MinSide or > MaxSide)
            throw new ArgumentException($"The photo must be between {MinSide} and {MaxSide} pixels on each side.");
    }

    private static ArgumentException Damaged() => new("The photo is damaged or incomplete. Try another one.");
}
