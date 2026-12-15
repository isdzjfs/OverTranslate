using System.Drawing;
using System.Windows;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

// Visible height on a flat background, not an estimate of the font's nominal size.
internal static class TextInkMetrics
{
    internal static List<OcrTextBlock> Annotate(Bitmap bitmap, IReadOnlyList<OcrTextBlock> blocks)
    {
        if (!NeedsInkMeasurement(blocks))
            return blocks is List<OcrTextBlock> list ? list : [.. blocks];

        using var pixels = OnnxOcrEngine.ConvertToSkBitmap(bitmap);
        return AnnotateCore(pixels, blocks);
    }

    internal static List<OcrTextBlock> Annotate(SKBitmap pixels, IReadOnlyList<OcrTextBlock> blocks)
    {
        if (!NeedsInkMeasurement(blocks))
            return blocks is List<OcrTextBlock> list ? list : [.. blocks];

        return AnnotateCore(pixels, blocks);
    }

    /// <summary>
    /// <c>LayoutInkHeight</c> is read solely by <c>OcrTextBlockGrouper.JudgeNextLine</c> when two
    /// unmerged lines carry different <see cref="OcrTextBlock.LayoutScript"/> values and both have
    /// non-null ink measurements (which requires <c>Height &gt;= 6 &amp;&amp; Width &gt;= Height * 8</c>).
    /// Skipping single-script or empty captures is therefore 100% lossless.
    /// </summary>
    internal static bool NeedsInkMeasurement(IReadOnlyList<OcrTextBlock> blocks)
    {
        if (blocks.Count < 2)
            return false;

        OcrLayoutScript? firstEligibleScript = null;
        for (var i = 0; i < blocks.Count; i++)
        {
            var box = blocks[i].LayoutBounds;
            if (box.Height < 6 || box.Width < box.Height * 8)
                continue;

            var script = blocks[i].LayoutScript;
            if (firstEligibleScript is null)
                firstEligibleScript = script;
            else if (firstEligibleScript.Value != script)
                return true;
        }

        return false;
    }

    private static List<OcrTextBlock> AnnotateCore(SKBitmap pixels, IReadOnlyList<OcrTextBlock> blocks)
    {
        var result = new List<OcrTextBlock>(blocks.Count);
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            result.Add(b with { LayoutInkHeight = Measure(pixels, b.LayoutBounds) });
        }
        return result;
    }

    internal static double? Measure(SKBitmap pixels, Rect box)
    {
        // Short strings have too much glyph-dependent variation to provide this evidence.
        if (box.Height < 6 || box.Width < box.Height * 8) return null;
        var left = Math.Max(0, (int)Math.Floor(box.Left));
        var top = Math.Max(0, (int)Math.Floor(box.Top));
        var right = Math.Min(pixels.Width, (int)Math.Ceiling(box.Right));
        var bottom = Math.Min(pixels.Height, (int)Math.Ceiling(box.Bottom));
        if (right <= left || bottom <= top) return null;
        var step = Math.Max(1, (right - left) / 512);

        if (pixels.ColorType == SKColorType.Bgra8888 && pixels.BytesPerPixel == 4)
            return MeasureBgra8888(pixels, box.Height, left, top, right, bottom, step);

        return MeasureFallback(pixels, box.Height, left, top, right, bottom, step);
    }

    private static unsafe double? MeasureBgra8888(
        SKBitmap pixels, double boxHeight, int left, int top, int right, int bottom, int step)
    {
        var span = pixels.GetPixelSpan();
        if (span.IsEmpty)
            return null;

        var rowBytes = pixels.RowBytes;
        var isPremul = pixels.AlphaType == SKAlphaType.Premul;
        var rowCount = bottom - top;
        Span<int> histogram = stackalloc int[4096];
        var total = 0;

        fixed (byte* basePtr = span)
        {
            for (var y = top; y < bottom; y++)
            {
                byte* rowPtr = basePtr + (long)y * rowBytes;
                for (var x = left; x < right; x += step)
                {
                    byte* p = rowPtr + x * 4;
                    int r, g, b;
                    if (!isPremul || p[3] == 255)
                    {
                        b = p[0];
                        g = p[1];
                        r = p[2];
                    }
                    else
                    {
                        var c = pixels.GetPixel(x, y);
                        r = c.Red;
                        g = c.Green;
                        b = c.Blue;
                    }

                    histogram[(r >> 4) << 8 | (g >> 4) << 4 | (b >> 4)]++;
                    total++;
                }
            }

            var mode = 0;
            var modeCount = histogram[0];
            for (var i = 1; i < 4096; i++)
            {
                var count = histogram[i];
                if (count > modeCount)
                {
                    modeCount = count;
                    mode = i;
                }
            }

            if (modeCount < total * 0.45) return null;

            var red = (mode >> 8) * 16 + 8;
            var green = ((mode >> 4) & 15) * 16 + 8;
            var blue = (mode & 15) * 16 + 8;

            var border = 0;
            var borderInk = 0;
            byte* topRowPtr = basePtr + (long)top * rowBytes;
            byte* bottomRowPtr = basePtr + (long)(bottom - 1) * rowBytes;
            for (var x = left; x < right; x += step)
            {
                border += 2;
                if (IsInkBgra(pixels, topRowPtr + x * 4, x, top, isPremul, red, green, blue)) borderInk++;
                if (IsInkBgra(pixels, bottomRowPtr + x * 4, x, bottom - 1, isPremul, red, green, blue)) borderInk++;
            }

            if (borderInk > border * 0.1) return null;

            Span<int> rows = rowCount <= 1024 ? stackalloc int[rowCount] : new int[rowCount];
            var peak = 0;
            for (var y = top; y < bottom; y++)
            {
                byte* rowPtr = basePtr + (long)y * rowBytes;
                var rowInk = 0;
                for (var x = left; x < right; x += step)
                {
                    if (IsInkBgra(pixels, rowPtr + x * 4, x, y, isPremul, red, green, blue))
                        rowInk++;
                }

                rows[y - top] = rowInk;
                if (rowInk > peak)
                    peak = rowInk;
            }

            return HeightFromRowCounts(rows, peak, boxHeight);
        }
    }

    private static unsafe bool IsInkBgra(
        SKBitmap pixels, byte* p, int x, int y, bool isPremul, int red, int green, int blue)
    {
        int r, g, b;
        if (!isPremul || p[3] == 255)
        {
            b = p[0];
            g = p[1];
            r = p[2];
        }
        else
        {
            var c = pixels.GetPixel(x, y);
            r = c.Red;
            g = c.Green;
            b = c.Blue;
        }

        return Math.Max(Math.Abs(r - red), Math.Max(Math.Abs(g - green), Math.Abs(b - blue))) > 40;
    }

    private static double? MeasureFallback(
        SKBitmap pixels, double boxHeight, int left, int top, int right, int bottom, int step)
    {
        Span<int> histogram = stackalloc int[4096];
        var total = 0;
        for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x += step)
            {
                var c = pixels.GetPixel(x, y);
                histogram[(c.Red >> 4) << 8 | (c.Green >> 4) << 4 | (c.Blue >> 4)]++;
                total++;
            }

        var mode = 0;
        var modeCount = histogram[0];
        for (var i = 1; i < 4096; i++)
        {
            var count = histogram[i];
            if (count > modeCount)
            {
                modeCount = count;
                mode = i;
            }
        }

        if (modeCount < total * 0.45) return null;
        var red = (mode >> 8) * 16 + 8;
        var green = ((mode >> 4) & 15) * 16 + 8;
        var blue = (mode & 15) * 16 + 8;
        bool IsInk(SKColor c) => Math.Max(Math.Abs(c.Red - red),
            Math.Max(Math.Abs(c.Green - green), Math.Abs(c.Blue - blue))) > 40;

        var border = 0;
        var borderInk = 0;
        for (var x = left; x < right; x += step)
        {
            border += 2;
            if (IsInk(pixels.GetPixel(x, top))) borderInk++;
            if (IsInk(pixels.GetPixel(x, bottom - 1))) borderInk++;
        }

        if (borderInk > border * 0.1) return null;

        var rowCount = bottom - top;
        Span<int> rows = rowCount <= 1024 ? stackalloc int[rowCount] : new int[rowCount];
        var peak = 0;
        for (var y = top; y < bottom; y++)
        {
            var rowInk = 0;
            for (var x = left; x < right; x += step)
                if (IsInk(pixels.GetPixel(x, y))) rowInk++;
            rows[y - top] = rowInk;
            if (rowInk > peak) peak = rowInk;
        }

        return HeightFromRowCounts(rows, peak, boxHeight);
    }

    private static double? HeightFromRowCounts(ReadOnlySpan<int> rows, int peak, double boxHeight)
    {
        if (peak < 3) return null;
        var threshold = peak * 0.1;
        var first = -1;
        var last = -1;
        for (var i = 0; i < rows.Length; i++)
        {
            if (rows[i] > threshold)
            {
                if (first < 0) first = i;
                last = i;
            }
        }

        if (first < 0) return null;
        var height = last - first + 1;
        return height >= 4 && height < boxHeight * 0.95 ? height : null;
    }
}
