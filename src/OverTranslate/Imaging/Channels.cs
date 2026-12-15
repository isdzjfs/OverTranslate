using System.Drawing;

namespace OverTranslate.Imaging;

/// <summary>Putting channels together, tiling, and padding.</summary>
internal static unsafe class Channels
{
    /// <summary>Three single-channel float images as the channels of one.</summary>
    public static ImageBuffer Merge(ImageBuffer first, ImageBuffer second, ImageBuffer third)
    {
        if (first.Type != PixelType.F32C1) throw new NotSupportedException($"Merging {first.Type}.");
        ImageBuffer.RequireSameShape(first, second);
        ImageBuffer.RequireSameShape(first, third);
        var target = ImageBuffer.Uninitialized(first.Size, PixelType.F32C3);
        int width = first.Width;
        ParallelRows.For(first.Height, width * 3, y =>
        {
            float* a = first.Row<float>(y), b = second.Row<float>(y), c = third.Row<float>(y), d = target.Row<float>(y);
            for (int x = 0; x < width; x++, d += 3)
            {
                d[0] = a[x];
                d[1] = b[x];
                d[2] = c[x];
            }
        });
        return target;
    }

    /// <summary>The same single-channel float image in all three channels.</summary>
    public static ImageBuffer Spread(ImageBuffer single) => Merge(single, single, single);

    /// <summary><paramref name="source"/> repeated <paramref name="down"/> times down and <paramref name="across"/> times across.</summary>
    public static ImageBuffer Tile(ImageBuffer source, int down, int across)
    {
        var target = ImageBuffer.Uninitialized(source.Width * across, source.Height * down, source.Type);
        int bytes = source.RowBytes;
        for (int y = 0; y < target.Height; y++)
        {
            byte* from = source.Row(y % source.Height), to = target.Row(y);
            for (int i = 0; i < across; i++) Buffer.MemoryCopy(from, to + (long)i * bytes, bytes, bytes);
        }
        return target;
    }

    /// <summary>A new image with the edge pixels repeated outward by the given amounts.</summary>
    public static ImageBuffer PadReplicate(ImageBuffer source, int top, int bottom, int left, int right)
    {
        if (source.IsEmpty) throw new ArgumentException("Nothing to replicate.");
        ArgumentOutOfRangeException.ThrowIfNegative(top);
        ArgumentOutOfRangeException.ThrowIfNegative(bottom);
        ArgumentOutOfRangeException.ThrowIfNegative(left);
        ArgumentOutOfRangeException.ThrowIfNegative(right);

        if (top == 0 && bottom == 0 && left == 0 && right == 0)
            return source.Clone();

        int srcWidth = source.Width, srcHeight = source.Height;
        int size = source.Type.PixelSize();
        var target = ImageBuffer.Uninitialized(srcWidth + left + right, srcHeight + top + bottom, source.Type);
        int srcRowBytes = source.RowBytes, targetRowBytes = target.RowBytes;
        long leftBytes = (long)left * size;
        long rightOffset = (long)(left + srcWidth) * size;
        long lastPixelOffset = (long)(srcWidth - 1) * size;

        for (int sy = 0; sy < srcHeight; sy++)
        {
            byte* from = source.Row(sy);
            byte* to = target.Row(top + sy);
            if (left > 0) FillPixel(to, from, left, size);
            Buffer.MemoryCopy(from, to + leftBytes, srcRowBytes, srcRowBytes);
            if (right > 0) FillPixel(to + rightOffset, from + lastPixelOffset, right, size);
        }

        if (top > 0)
        {
            byte* firstRow = target.Row(top);
            for (int y = 0; y < top; y++)
                Buffer.MemoryCopy(firstRow, target.Row(y), targetRowBytes, targetRowBytes);
        }

        if (bottom > 0)
        {
            byte* lastRow = target.Row(top + srcHeight - 1);
            for (int y = top + srcHeight; y < target.Height; y++)
                Buffer.MemoryCopy(lastRow, target.Row(y), targetRowBytes, targetRowBytes);
        }

        return target;
    }

    private static void FillPixel(byte* dst, byte* pixel, int count, int size)
    {
        switch (size)
        {
            case 1:
                new Span<byte>(dst, count).Fill(*pixel);
                break;
            case 3:
                byte b = pixel[0], g = pixel[1], r = pixel[2];
                for (int i = 0; i < count; i++, dst += 3)
                {
                    dst[0] = b;
                    dst[1] = g;
                    dst[2] = r;
                }
                break;
            case 4:
                new Span<uint>(dst, count).Fill(*(uint*)pixel);
                break;
            default:
                for (int i = 0; i < count; i++)
                    Buffer.MemoryCopy(pixel, dst + (long)i * size, size, size);
                break;
        }
    }

    /// <summary>The <paramref name="area"/> of <paramref name="source"/> as an isolated copy.</summary>
    public static ImageBuffer Crop(ImageBuffer source, Rectangle area)
    {
        using var view = new ImageBuffer(source, area);
        return view.Clone();
    }
}
