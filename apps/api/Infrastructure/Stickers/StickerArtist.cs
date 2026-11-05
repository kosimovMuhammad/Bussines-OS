using BusinessOS.Application.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace BusinessOS.Infrastructure.Stickers;

// Draws the built-in stickers with plain vector shapes (no fonts, no external assets): 512x512, transparent
// background, anti-aliased, lossless WebP (a few KB each - well under the 100 KB static-sticker limit).
public class StickerArtist : IStickerImageFactory
{
    private const float S = StickerCatalog.Size;
    private static readonly Color Yellow = Color.ParseHex("FFCC33");
    private static readonly Color Outline = Color.ParseHex("E0A100");
    private static readonly Color Dark = Color.ParseHex("4A3200");
    private static readonly Color Red = Color.ParseHex("E5383B");
    private static readonly Color Green = Color.ParseHex("2FA84F");
    private static readonly Color Blue = Color.ParseHex("3A86FF");
    private static readonly Color Cream = Color.ParseHex("FFF8E7");

    public byte[] RenderWebp(StickerDefinition sticker)
    {
        using var image = new Image<Rgba32>(StickerCatalog.Size, StickerCatalog.Size);
        image.Mutate(ctx =>
        {
            switch (sticker.Id)
            {
                case "smile": Face(ctx, eyes: Eyes.Open, mouth: Mouth.Smile); break;
                case "wink": Face(ctx, eyes: Eyes.Wink, mouth: Mouth.Smile); break;
                case "laugh": Face(ctx, eyes: Eyes.Happy, mouth: Mouth.OpenSmile); break;
                case "sad": Face(ctx, eyes: Eyes.Open, mouth: Mouth.Frown); Tear(ctx); break;
                case "surprised": Face(ctx, eyes: Eyes.Open, mouth: Mouth.Round); break;
                case "cool": Face(ctx, eyes: Eyes.Shades, mouth: Mouth.Smile); break;
                case "heart": Heart(ctx); break;
                case "star": Star(ctx); break;
                case "check": Badge(ctx, Green); ctx.DrawLine(Color.White, 46, new PointF(S * 0.28f, S * 0.52f), new PointF(S * 0.44f, S * 0.68f), new PointF(S * 0.74f, S * 0.34f)); break;
                case "cross": Badge(ctx, Red); ctx.DrawLine(Color.White, 46, new PointF(S * 0.32f, S * 0.32f), new PointF(S * 0.68f, S * 0.68f)); ctx.DrawLine(Color.White, 46, new PointF(S * 0.68f, S * 0.32f), new PointF(S * 0.32f, S * 0.68f)); break;
                case "envelope": Envelope(ctx); break;
                case "clock": Clock(ctx); break;
                default: Badge(ctx, Blue); break;
            }
        });

        using var stream = new MemoryStream();
        image.Save(stream, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
        return stream.ToArray();
    }

    private enum Eyes { Open, Wink, Happy, Shades }

    private enum Mouth { Smile, OpenSmile, Frown, Round }

    private static void Face(IImageProcessingContext ctx, Eyes eyes, Mouth mouth)
    {
        ctx.Fill(Outline, new EllipsePolygon(S / 2, S / 2, S * 0.47f));
        ctx.Fill(Yellow, new EllipsePolygon(S / 2, S / 2, S * 0.44f));

        float ex = S * 0.2f, ey = S * 0.38f;
        switch (eyes)
        {
            case Eyes.Open:
                ctx.Fill(Dark, new EllipsePolygon(S / 2 - ex, ey, 24, 34));
                ctx.Fill(Dark, new EllipsePolygon(S / 2 + ex, ey, 24, 34));
                break;
            case Eyes.Wink:
                ctx.Fill(Dark, new EllipsePolygon(S / 2 - ex, ey, 24, 34));
                ctx.DrawLine(Dark, 14, Arc(S / 2 + ex, ey + 6, 30, 200, 340, 12));
                break;
            case Eyes.Happy:
                ctx.DrawLine(Dark, 14, Arc(S / 2 - ex, ey + 14, 30, 200, 340, 12));
                ctx.DrawLine(Dark, 14, Arc(S / 2 + ex, ey + 14, 30, 200, 340, 12));
                break;
            case Eyes.Shades:
                ctx.Fill(Dark, new RectanglePolygon(S / 2 - ex - 52, ey - 28, 104, 60));
                ctx.Fill(Dark, new RectanglePolygon(S / 2 + ex - 52, ey - 28, 104, 60));
                ctx.DrawLine(Dark, 12, new PointF(S / 2 - 10, ey - 8), new PointF(S / 2 + 10, ey - 8));
                break;
        }

        var cy = S * 0.62f;
        switch (mouth)
        {
            case Mouth.Smile:
                ctx.DrawLine(Dark, 16, Arc(S / 2, cy - 20, 110, 20, 160, 24));
                break;
            case Mouth.OpenSmile:
                ctx.Fill(Dark, new Polygon(new LinearLineSegment(Arc(S / 2, cy - 30, 120, 0, 180, 30))));
                break;
            case Mouth.Frown:
                ctx.DrawLine(Dark, 16, Arc(S / 2, cy + 60, 90, 200, 340, 24));
                break;
            case Mouth.Round:
                ctx.Fill(Dark, new EllipsePolygon(S / 2, cy + 10, 34, 46));
                break;
        }
    }

    private static void Tear(IImageProcessingContext ctx) => ctx.Fill(Blue, new EllipsePolygon(S * 0.3f, S * 0.55f, 16, 26));

    private static void Heart(IImageProcessingContext ctx)
    {
        var points = new List<PointF>();
        for (var i = 0; i <= 100; i++)
        {
            var t = i / 100f * MathF.PI * 2;
            var x = 16 * MathF.Pow(MathF.Sin(t), 3);
            var y = 13 * MathF.Cos(t) - 5 * MathF.Cos(2 * t) - 2 * MathF.Cos(3 * t) - MathF.Cos(4 * t);
            points.Add(new PointF(S / 2 + x * 13.5f, S * 0.46f - y * 13.5f));
        }

        ctx.Fill(Red, new Polygon(new LinearLineSegment(points.ToArray())));
    }

    private static void Star(IImageProcessingContext ctx)
    {
        var points = new List<PointF>();
        for (var i = 0; i < 10; i++)
        {
            var radius = i % 2 == 0 ? S * 0.46f : S * 0.19f;
            var angle = -MathF.PI / 2 + i * MathF.PI / 5;
            points.Add(new PointF(S / 2 + radius * MathF.Cos(angle), S * 0.54f + radius * MathF.Sin(angle)));
        }

        ctx.Fill(Outline, new Polygon(new LinearLineSegment(points.ToArray())));
        ctx.Fill(Yellow, new Polygon(new LinearLineSegment(points.Select(p => new PointF(S / 2 + (p.X - S / 2) * 0.86f, S * 0.54f + (p.Y - S * 0.54f) * 0.86f)).ToArray())));
    }

    private static void Badge(IImageProcessingContext ctx, Color color)
    {
        ctx.Fill(color, new EllipsePolygon(S / 2, S / 2, S * 0.45f));
    }

    private static void Envelope(IImageProcessingContext ctx)
    {
        ctx.Fill(Blue, new RectanglePolygon(S * 0.1f, S * 0.24f, S * 0.8f, S * 0.54f));
        ctx.Fill(Cream, new RectanglePolygon(S * 0.15f, S * 0.29f, S * 0.7f, S * 0.44f));
        ctx.DrawLine(Blue, 18, new PointF(S * 0.12f, S * 0.27f), new PointF(S / 2, S * 0.55f), new PointF(S * 0.88f, S * 0.27f));
    }

    private static void Clock(IImageProcessingContext ctx)
    {
        ctx.Fill(Blue, new EllipsePolygon(S / 2, S / 2, S * 0.46f));
        ctx.Fill(Cream, new EllipsePolygon(S / 2, S / 2, S * 0.4f));
        ctx.DrawLine(Dark, 20, new PointF(S / 2, S / 2), new PointF(S / 2, S * 0.2f));
        ctx.DrawLine(Dark, 20, new PointF(S / 2, S / 2), new PointF(S * 0.7f, S * 0.6f));
    }

    // Points along a circular arc (degrees, 0 = right, clockwise on screen).
    private static PointF[] Arc(float cx, float cy, float radius, float fromDeg, float toDeg, int steps)
    {
        var points = new PointF[steps + 1];
        for (var i = 0; i <= steps; i++)
        {
            var angle = (fromDeg + (toDeg - fromDeg) * i / steps) * MathF.PI / 180;
            points[i] = new PointF(cx + radius * MathF.Cos(angle), cy + radius * MathF.Sin(angle));
        }

        return points;
    }
}

// ImageSharp.Drawing 3 draws through a canvas; these two helpers keep the artwork code above readable.
internal static class StickerDrawing
{
    public static void Fill(this IImageProcessingContext ctx, Color color, IPath path) =>
        ctx.Paint(canvas => canvas.Fill(new SolidBrush(color), path));

    public static void DrawLine(this IImageProcessingContext ctx, Color color, float width, params PointF[] points) =>
        ctx.Paint(canvas => canvas.DrawLine(Pens.Solid(color, width), points));
}
