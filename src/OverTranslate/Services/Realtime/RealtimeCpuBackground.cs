using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

/// <summary>Repairs one captured frame, shared by every overlay patch in that refresh only.</summary>
internal static class RealtimeCpuBackground
{
    public static Bitmap Repair(
        Bitmap frame, IReadOnlyList<TranslatedBlock> blocks, CancellationToken token = default, bool addGrain = true)
    {
        token.ThrowIfCancellationRequested();
        var regions = CollectRegions(blocks);
        if (regions.Length == 0) return (Bitmap)frame.Clone();

        using var source = ImageBuffer.Uninitialized(frame.Width, frame.Height, PixelType.U8C3);
        Transfer(frame, new Rectangle(0, 0, frame.Width, frame.Height), source);
        using var mask = CpuTextMask.Build(source, regions);
        using var repaired = CpuHoleRepair.Repair(source, mask, token, addGrain);
        token.ThrowIfCancellationRequested();

        var bitmap = new Bitmap(frame.Width, frame.Height, PixelFormat.Format24bppRgb);
        try
        {
            Transfer(bitmap, repaired.Image, toImage: false);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Repairs <paramref name="frame"/> directly through <see cref="ImageBuffer"/> and returns packed
    /// BGR24 bytes without intermediate <see cref="Bitmap.Clone"/> round-trips.
    /// </summary>
    internal static byte[] RepairToBgr(
        Bitmap frame, IReadOnlyList<TranslatedBlock> blocks, CancellationToken token = default, bool addGrain = true)
    {
        token.ThrowIfCancellationRequested();
        var regions = CollectRegions(blocks);
        if (regions.Length == 0)
            return ReadBgr(frame);

        using var source = ImageBuffer.Uninitialized(frame.Width, frame.Height, PixelType.U8C3);
        Transfer(frame, new Rectangle(0, 0, frame.Width, frame.Height), source);
        using var mask = CpuTextMask.Build(source, regions);
        using var repaired = CpuHoleRepair.Repair(source, mask, token, addGrain);
        token.ThrowIfCancellationRequested();
        return ExportBgr(repaired.Image);
    }

    /// <summary>
    /// Repairs a shared immutable <see cref="CapturedFramePixels"/> snapshot directly through
    /// <see cref="ImageBuffer"/> with zero <see cref="Bitmap.LockBits"/> calls.
    /// </summary>
    internal static byte[] RepairToBgr(
        CapturedFramePixels frame, IReadOnlyList<TranslatedBlock> blocks, CancellationToken token = default, bool addGrain = true)
    {
        token.ThrowIfCancellationRequested();
        var regions = CollectRegions(blocks);
        if (regions.Length == 0)
            return frame.BgrBytes;

        using var source = ImageBuffer.Uninitialized(frame.Width, frame.Height, PixelType.U8C3);
        frame.CopyTo(source);
        using var mask = CpuTextMask.Build(source, regions);
        using var repaired = CpuHoleRepair.Repair(source, mask, token, addGrain);
        token.ThrowIfCancellationRequested();
        return ExportBgr(repaired.Image);
    }

    private static CpuTextRegion[] CollectRegions(IReadOnlyList<TranslatedBlock> blocks) =>
        blocks.Where(b => !string.IsNullOrWhiteSpace(b.TranslatedText))
            .SelectMany(Regions).ToArray();

    /// <summary>
    /// How far past its boxes the erase would take each block's ink, in <paramref name="frame"/>'s
    /// pixels — see <see cref="CpuTextMask.Overhang"/>: one entry per block, null for a block with
    /// nothing followed past its boxes, a tilted one, or one with no text.
    /// </summary>
    /// <remarks>
    /// <para>All of a window's blocks in one pass, as the erase takes them: the frame is converted
    /// once, and each line's room to its neighbours is measured against every other line the window
    /// draws, not only its own block's.</para>
    ///
    /// <para>Only the part of the frame the lines and their reach take up is converted. Converting it
    /// is not what this costs — a 1337 by 168 crop is half a millisecond to lock, copy and turn
    /// grey, against five to thirteen for the mask over it — the hats are; but there is no reason to convert picture no line is near.</para>
    /// </remarks>
    public static Rectangle?[] Overhang(Bitmap frame, IReadOnlyList<TranslatedBlock> blocks)
    {
        var reach = new Rectangle?[blocks.Count];
        var lines = new List<(int Block, System.Windows.Rect Row)>();
        for (int index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            if (block.Tilt is not null || string.IsNullOrWhiteSpace(block.TranslatedText)) continue;
            foreach (var row in block.SourceLineBounds is { Count: > 0 } rows ? rows : [block.Bounds])
                if (!row.IsEmpty && double.IsFinite(row.X + row.Y + row.Width + row.Height))
                    lines.Add((index, row));
        }
        if (lines.Count == 0) return reach;

        var union = lines.Select(line => line.Row).Aggregate(System.Windows.Rect.Union);
        int margin = CpuTextMask.FurthestReach + 2;
        var crop = Rectangle.Intersect(new Rectangle(0, 0, frame.Width, frame.Height), Rectangle.FromLTRB(
            (int)Math.Floor(union.Left) - margin, (int)Math.Floor(union.Top) - margin,
            (int)Math.Ceiling(union.Right) + margin, (int)Math.Ceiling(union.Bottom) + margin));
        if (crop.Width <= 0 || crop.Height <= 0) return reach;

        using var source = ImageBuffer.Uninitialized(crop.Width, crop.Height, PixelType.U8C3);
        Transfer(frame, crop, source);
        var regions = lines.Select(line => new CpuTextRegion(line.Row.X - crop.X, line.Row.Y - crop.Y,
            line.Row.Width, line.Row.Height, blocks[line.Block].RenderGlyphHeight)).ToArray();
        var followed = CpuTextMask.Overhang(source, regions);
        for (int index = 0; index < lines.Count; index++)
        {
            if (followed[index] is not { } line) continue;
            var placed = new Rectangle(line.X + crop.X, line.Y + crop.Y, line.Width, line.Height);
            int block = lines[index].Block;
            reach[block] = reach[block] is { } soFar ? Rectangle.Union(soFar, placed) : placed;
        }
        return reach;
    }

    // A group off a tilted card is erased inside its lines' own quadrilaterals only: its upright
    // boxes reach off the card and into the comments either side — see Ocr.TiltedText.
    private static IEnumerable<CpuTextRegion> Regions(TranslatedBlock block)
    {
        var within = block.Tilt?.EraseQuads;
        return (block.SourceLineBounds is { Count: > 0 } lines ? lines : [block.Bounds])
            .Select(r => new CpuTextRegion(r.X, r.Y, r.Width, r.Height, block.RenderGlyphHeight, within));
    }

    private static unsafe void Transfer(Bitmap frame, Rectangle crop, ImageBuffer image)
    {
        if (frame.PixelFormat is PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb)
        {
            var data32 = frame.LockBits(crop, ImageLockMode.ReadOnly, frame.PixelFormat);
            try
            {
                int width = crop.Width;
                for (int y = 0; y < crop.Height; y++)
                {
                    byte* src = (byte*)data32.Scan0 + (long)y * data32.Stride;
                    byte* dst = image.Row(y);
                    for (int x = 0; x < width; x++)
                    {
                        dst[0] = src[0];
                        dst[1] = src[1];
                        dst[2] = src[2];
                        src += 4;
                        dst += 3;
                    }
                }
            }
            finally { frame.UnlockBits(data32); }
            return;
        }

        var data = frame.LockBits(crop, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int bytes = crop.Width * 3;
            for (int y = 0; y < crop.Height; y++)
                Buffer.MemoryCopy((byte*)data.Scan0 + (long)y * data.Stride, image.Row(y), bytes, bytes);
        }
        finally { frame.UnlockBits(data); }
    }

    private static unsafe byte[] ReadBgr(Bitmap frame)
    {
        var bounds = new Rectangle(0, 0, frame.Width, frame.Height);
        int width = frame.Width, height = frame.Height, rowBytes = checked(width * 3);
        var bgr = GC.AllocateUninitializedArray<byte>(checked(rowBytes * height));

        if (frame.PixelFormat is PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb)
        {
            var data32 = frame.LockBits(bounds, ImageLockMode.ReadOnly, frame.PixelFormat);
            try
            {
                fixed (byte* dstBase = bgr)
                {
                    for (int y = 0; y < height; y++)
                    {
                        byte* src = (byte*)data32.Scan0 + (long)y * data32.Stride;
                        byte* dst = dstBase + (long)y * rowBytes;
                        for (int x = 0; x < width; x++)
                        {
                            dst[0] = src[0];
                            dst[1] = src[1];
                            dst[2] = src[2];
                            src += 4;
                            dst += 3;
                        }
                    }
                }
            }
            finally { frame.UnlockBits(data32); }
            return bgr;
        }

        var data = frame.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            fixed (byte* dstBase = bgr)
            {
                for (int y = 0; y < height; y++)
                    Buffer.MemoryCopy((byte*)data.Scan0 + (long)y * data.Stride, dstBase + (long)y * rowBytes, rowBytes, rowBytes);
            }
        }
        finally { frame.UnlockBits(data); }
        return bgr;
    }

    private static unsafe byte[] ExportBgr(ImageBuffer image)
    {
        int rowBytes = checked(image.Width * 3);
        var bgr = GC.AllocateUninitializedArray<byte>(checked(rowBytes * image.Height));
        fixed (byte* dstBase = bgr)
        {
            if (image.IsContinuous)
            {
                long total = (long)rowBytes * image.Height;
                Buffer.MemoryCopy(image.Data, dstBase, total, total);
            }
            else
            {
                for (int y = 0; y < image.Height; y++)
                    Buffer.MemoryCopy(image.Row(y), dstBase + (long)y * rowBytes, rowBytes, rowBytes);
            }
        }
        return bgr;
    }

    private static unsafe void Transfer(Bitmap bitmap, ImageBuffer image, bool toImage)
    {
        var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(bounds, toImage ? ImageLockMode.ReadOnly : ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            int bytes = bitmap.Width * 3;
            for (int y = 0; y < bounds.Height; y++)
            {
                byte* pixels = (byte*)data.Scan0 + (long)y * data.Stride;
                if (toImage) Buffer.MemoryCopy(pixels, image.Row(y), bytes, bytes);
                else Buffer.MemoryCopy(image.Row(y), pixels, bytes, bytes);
            }
        }
        finally { bitmap.UnlockBits(data); }
    }
}
