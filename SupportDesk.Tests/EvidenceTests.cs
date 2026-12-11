using System.Buffers.Binary;
using Microsoft.AspNetCore.Http;
using SkiaSharp;
using Xunit;

namespace SupportDesk.Tests;

public sealed class EvidenceTests
{
    [Theory]
    [InlineData(1, false, "red")]
    [InlineData(2, false, "green")]
    [InlineData(3, false, "yellow")]
    [InlineData(4, false, "blue")]
    [InlineData(5, true, "red")]
    [InlineData(6, true, "blue")]
    [InlineData(7, true, "yellow")]
    [InlineData(8, true, "green")]
    public async Task JpegIsCorrectlyOrientedAndDoesNotRetainExif(int orientation, bool swapped, string corner)
    {
        var expected = corner switch { "red" => SKColors.Red, "green" => SKColors.Lime, "yellow" => SKColors.Yellow, _ => SKColors.Blue };
        using var fixture = JpegWithOrientation(orientation);
        using (var source = SKCodec.Create(fixture)) Assert.Equal((SKEncodedOrigin)orientation, source.EncodedOrigin);
        var bytes = fixture.ToArray();
        await using var stream = new MemoryStream(bytes);
        var upload = new FormFile(stream, 0, bytes.Length, "evidence", "phone-photo.jpeg");
        var saved = await EvidenceLimits.ReadAsync(upload, default);

        Assert.Equal("phone-photo.jpg", saved.FileName);
        Assert.True(saved.Content.AsSpan().IndexOf("Exif\0\0"u8) < 0);
        using var image = SKBitmap.Decode(saved.Content);
        Assert.Equal(swapped ? 24 : 40, image.Width);
        Assert.Equal(swapped ? 40 : 24, image.Height);
        var actual = image.GetPixel(image.Width / 4, image.Height / 4);
        Assert.InRange(Math.Abs(actual.Red - expected.Red), 0, 24);
        Assert.InRange(Math.Abs(actual.Green - expected.Green), 0, 24);
        Assert.InRange(Math.Abs(actual.Blue - expected.Blue), 0, 24);
    }

    private static SKData JpegWithOrientation(int orientation)
    {
        using var bitmap = new SKBitmap(40, 24);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint())
        {
            paint.Color = SKColors.Red;
            canvas.DrawRect(0, 0, 20, 12, paint);
            paint.Color = SKColors.Lime;
            canvas.DrawRect(20, 0, 20, 12, paint);
            paint.Color = SKColors.Blue;
            canvas.DrawRect(0, 12, 20, 12, paint);
            paint.Color = SKColors.Yellow;
            canvas.DrawRect(20, 12, 20, 12, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 100);
        var bytes = jpeg.ToArray();
        byte[] exif = [69, 120, 105, 102, 0, 0, 73, 73, 42, 0, 8, 0, 0, 0, 1, 0,
            0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0];
        Span<byte> marker = [0xff, 0xe1, 0, 0];
        BinaryPrimitives.WriteUInt16BigEndian(marker[2..], (ushort)(exif.Length + 2));
        using var buffer = new MemoryStream();
        buffer.Write(bytes.AsSpan(0, 2));
        buffer.Write(marker);
        buffer.Write(exif);
        buffer.Write(bytes.AsSpan(2));
        return SKData.CreateCopy(buffer.ToArray());
    }
}
