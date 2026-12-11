using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace SupportDesk;

public static class EvidenceLimits
{
    public const int MaxFiles = 3;
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxLogBytes = 256 * 1024;
    public const int MaxRequestBytes = MaxFiles * MaxFileBytes + 64 * 1024;
    public const string UploadPolicy = "ScreenshotUpload";
    public const string ReadPolicy = "ScreenshotRead";

    private const int MaxEdge = 4096;
    private const int MaxPixels = 12_000_000;

    public static async Task<TicketEvidence> ReadAsync(IFormFile file, CancellationToken ct)
    {
        if (file.Length is <= 0 or > MaxFileBytes)
        {
            throw new EvidenceException("Each attachment must be non-empty and no larger than 2 MB.");
        }

        var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var isLog = extension is ".log" or ".txt";
        if (isLog && file.Length > MaxLogBytes)
            throw new EvidenceException("Text logs must be 256 KB or smaller.");

        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        if (isLog) return ReadLog(name, extension, bytes);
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

        // Bake orientation into fresh pixels before discarding EXIF and PNG text metadata.
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        if (codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            throw new EvidenceException("The screenshot could not be decoded. Try exporting it again.");
        }

        using var oriented = Orient(bitmap, codec.EncodedOrigin);
        using var image = SKImage.FromBitmap(oriented ?? bitmap);
        using var cleaned = image?.Encode(format.Value, quality: 88);
        if (cleaned is null || cleaned.Size is <= 0 or > MaxFileBytes)
        {
            throw new EvidenceException("The processed screenshot is larger than 2 MB. Resize it and try again.");
        }

        var jpeg = format == SKEncodedImageFormat.Jpeg;
        return new TicketEvidence
        {
            FileName = SafeName(name, "screenshot") + (jpeg ? ".jpg" : ".png"),
            ContentType = jpeg ? "image/jpeg" : "image/png",
            SizeBytes = (int)cleaned.Size,
            Content = cleaned.ToArray()
        };
    }

    private static SKBitmap? Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        var w = source.Width;
        var h = source.Height;
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity
        };
        if (origin == SKEncodedOrigin.TopLeft || matrix == SKMatrix.Identity) return null;
        var swapped = matrix.ScaleX == 0;
        var output = new SKBitmap(new SKImageInfo(swapped ? h : w, swapped ? w : h, source.ColorType, source.AlphaType));
        using var canvas = new SKCanvas(output);
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        return output;
    }

    private static TicketEvidence ReadLog(string name, string extension, ReadOnlySpan<byte> bytes)
    {
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\ufeff'); }
        catch (DecoderFallbackException) { throw new EvidenceException("Upload a plain UTF-8 text log."); }
        if (string.IsNullOrWhiteSpace(text) || text.Any(character => char.IsControl(character) && character is not ('\t' or '\n' or '\r')))
            throw new EvidenceException("Upload a plain UTF-8 text log.");
        var content = Encoding.UTF8.GetBytes(text);
        return new TicketEvidence { FileName = SafeName(name, "log") + extension,
            ContentType = "text/plain; charset=utf-8", Content = content, SizeBytes = content.Length };
    }

    private static string SafeName(string fileName, string fallback)
    {
        var name = Regex.Replace(Path.GetFileNameWithoutExtension(fileName), @"[^\p{L}\p{N} ._-]", "_").Trim(' ', '.');
        return name.Length == 0 ? fallback : name[..Math.Min(72, name.Length)];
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
