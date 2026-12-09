using System.Text.RegularExpressions;
using SkiaSharp;

namespace SupportDesk;

public static class EvidenceLimits
{
    public const int MaxFiles = 3;
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxRequestBytes = MaxFiles * MaxFileBytes + 64 * 1024;
    public const string UploadPolicy = "ScreenshotUpload";
    public const string ReadPolicy = "ScreenshotRead";

    private const int MaxEdge = 4096;
    private const int MaxPixels = 12_000_000;

    public static async Task<TicketEvidence> ReadImageAsync(IFormFile file, CancellationToken ct)
    {
        if (file.Length is <= 0 or > MaxFileBytes)
        {
            throw new EvidenceException("Each screenshot must be between 1 byte and 2 MB.");
        }

        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        var format = GetFormat(bytes);
        if (format is null)
        {
            throw new EvidenceException("Upload a valid PNG or JPEG screenshot.");
        }

        using var encoded = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(encoded);
        if (codec is null || codec.EncodedFormat != format)
        {
            throw new EvidenceException("Upload a valid PNG or JPEG screenshot.");
        }

        var width = codec.Info.Width;
        var height = codec.Info.Height;
        if (width is < 1 or > MaxEdge || height is < 1 or > MaxEdge || (long)width * height > MaxPixels)
        {
            throw new EvidenceException("Use a screenshot up to 4,096 pixels per side and 12 megapixels.");
        }
        if (codec.FrameCount > 1)
        {
            throw new EvidenceException("Upload a still screenshot.");
        }

        // Encode fresh pixels to discard payload metadata such as JPEG EXIF and PNG text chunks.
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            throw new EvidenceException("The screenshot could not be decoded. Try exporting it again.");
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var cleaned = image?.Encode(format.Value, quality: 88);
        if (cleaned is null || cleaned.Size is <= 0 or > MaxFileBytes)
        {
            throw new EvidenceException("The processed screenshot is larger than 2 MB. Resize it and try again.");
        }

        var jpeg = format == SKEncodedImageFormat.Jpeg;
        var filename = Path.GetFileNameWithoutExtension(file.FileName.Replace('\\', '/'));
        var safeName = Regex.Replace(filename, @"[^\p{L}\p{N} ._-]", "_").Trim(' ', '.');
        if (safeName.Length > 72) safeName = safeName[..72];
        if (safeName.Length == 0) safeName = "screenshot";
        return new TicketEvidence
        {
            FileName = safeName + (jpeg ? ".jpg" : ".png"),
            ContentType = jpeg ? "image/jpeg" : "image/png",
            SizeBytes = (int)cleaned.Size,
            Content = cleaned.ToArray()
        };
    }

    private static SKEncodedImageFormat? GetFormat(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        ReadOnlySpan<byte> jpegSignature = [255, 216, 255];
        if (bytes.StartsWith(pngSignature)) return SKEncodedImageFormat.Png;
        if (bytes.StartsWith(jpegSignature)) return SKEncodedImageFormat.Jpeg;
        return null;
    }
}

public sealed class EvidenceException(string message) : Exception(message);
