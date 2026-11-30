using Amber.Core.Themes;
using SkiaSharp;

namespace Amber.App.Services;

/// <summary>把皮肤贴图渲染成正面头像和全身图（只用像素拼接，放大时不插值）。</summary>
public static class SkinRenderer
{
    private readonly record struct Part(int X, int Y, int W, int H, int ToX, int ToY, bool Mirror = false);

    public static (PixelLayer[] Head, PixelLayer[] Body)? Render(string skinPath, bool slim)
    {
        try
        {
            using var stream = File.OpenRead(skinPath);
            using var codec = SKCodec.Create(stream);
            if (codec is null) return null;
            var width = codec.Info.Width;
            var height = codec.Info.Height;
            if (width < 64 || width > 1024 || width % 64 != 0 || (height != width && height != width / 2)) return null;
            var scale = width / 64;
            using var source = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success) return null;
            var pixels = source.GetPixelSpan();

            var legacy = height == width / 2;
            var armWidth = slim ? 3 : 4;
            var head = Compose(pixels, width, scale, 8, 8,
            [
                new(8, 8, 8, 8, 0, 0),
                new(40, 8, 8, 8, 0, 0),
            ]);

            List<Part> body =
            [
                new(8, 8, 8, 8, 4, 0),
                new(20, 20, 8, 12, 4, 8),
                new(44, 20, armWidth, 12, 4 - armWidth, 8),
                legacy ? new(44, 20, armWidth, 12, 12, 8, Mirror: true) : new(36, 52, armWidth, 12, 12, 8),
                new(4, 20, 4, 12, 4, 20),
                legacy ? new(4, 20, 4, 12, 8, 20, Mirror: true) : new(20, 52, 4, 12, 8, 20),
                new(40, 8, 8, 8, 4, 0),
            ];
            if (!legacy)
            {
                body.AddRange(
                [
                    new(20, 36, 8, 12, 4, 8),
                    new(44, 36, armWidth, 12, 4 - armWidth, 8),
                    new(52, 52, armWidth, 12, 12, 8),
                    new(4, 36, 4, 12, 4, 20),
                    new(4, 52, 4, 12, 8, 20),
                ]);
            }
            return (head, Compose(pixels, width, scale, 16, 32, body));
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static PixelLayer[] Compose(ReadOnlySpan<byte> source, int sourceWidth, int scale, int w, int h, IReadOnlyList<Part> parts)
    {
        var target = new uint[w * h];
        foreach (var part in parts)
        {
            for (var y = 0; y < part.H; y++)
            for (var x = 0; x < part.W; x++)
            {
                var srcX = (part.Mirror ? part.X + part.W - 1 - x : part.X + x) * scale;
                var srcY = (part.Y + y) * scale;
                var s = (srcY * sourceWidth + srcX) * 4;
                if (source[s + 3] < 128) continue;
                target[(part.ToY + y) * w + part.ToX + x] = 0xff000000u
                    | (uint)source[s] << 16 | (uint)source[s + 1] << 8 | source[s + 2];
            }
        }

        var layers = target.Select((color, i) => (color, i)).Where(p => p.color != 0).GroupBy(p => p.color)
            .Select(g => new PixelLayer(g.Key, g.Select(p => new PixelBlock(p.i % w, p.i / w, 1, 1)).ToArray()));
        return [new PixelLayer(0, [new PixelBlock(0, 0, w, h)]), .. layers];
    }

    internal static bool CanDecode(byte[] png)
    {
        using var data = new MemoryStream(png, false);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.Info.Width != 64
            || codec.Info.Height is not (32 or 64)) return false;
        using var image = new SKBitmap(new SKImageInfo(64, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        return codec.GetPixels(image.Info, image.GetPixels()) == SKCodecResult.Success;
    }
}
