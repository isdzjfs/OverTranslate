using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OverTranslate.Imaging;
using GdiColor = System.Drawing.Color;

namespace OverTranslate.Services;

/// <summary>
/// An immutable, read-only packed BGR24 snapshot of a captured frame, read in a single
/// <see cref="Bitmap.LockBits"/> call so background repair and parallel colour sampling can read
/// the same pixels concurrently without GDI+ lock contention.
/// </summary>
internal sealed class CapturedFramePixels
{
    private readonly byte[] _bgr;

    private CapturedFramePixels(byte[] bgr, int width, int height)
    {
        _bgr = bgr;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride => Width * 3;

    public bool IsEmpty => Width <= 0 || Height <= 0;

    internal byte[] BgrBytes => _bgr;

    /// <summary>
    /// Snapshots <paramref name="frame"/> once into an immutable packed BGR24 buffer.
    /// Returns null when the bitmap is empty or cannot be locked.
    /// </summary>
    public static unsafe CapturedFramePixels? FromBitmap(Bitmap frame)
    {
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
            return null;

        var bounds = new Rectangle(0, 0, frame.Width, frame.Height);
        BitmapData? data = null;
        try
        {
            int width = frame.Width;
            int height = frame.Height;
            int dstStride = checked(width * 3);
            var bgr = GC.AllocateUninitializedArray<byte>(checked(dstStride * height));

            if (frame.PixelFormat is PixelFormat.Format32bppArgb or PixelFormat.Format32bppRgb)
            {
                data = frame.LockBits(bounds, ImageLockMode.ReadOnly, frame.PixelFormat);
                fixed (byte* dstBase = bgr)
                {
                    for (int y = 0; y < height; y++)
                    {
                        byte* src = (byte*)data.Scan0 + (long)y * data.Stride;
                        byte* dst = dstBase + (long)y * dstStride;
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
            else
            {
                data = frame.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                fixed (byte* dstBase = bgr)
                {
                    for (int y = 0; y < height; y++)
                    {
                        byte* src = (byte*)data.Scan0 + (long)y * data.Stride;
                        Buffer.MemoryCopy(src, dstBase + (long)y * dstStride, dstStride, dstStride);
                    }
                }
            }

            return new CapturedFramePixels(bgr, width, height);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (data is not null) frame.UnlockBits(data);
        }
    }

    /// <summary>Zero-copy <see cref="PixelWindow"/> view covering the whole frame.</summary>
    internal PixelWindow AsPixelWindow() =>
        new(_bgr, Width * 3, bytesPerPixel: 3, originX: 0, originY: 0);

    /// <summary>Copies the packed BGR24 pixels into a matching <see cref="PixelType.U8C3"/> buffer.</summary>
    internal unsafe void CopyTo(ImageBuffer target)
    {
        if (target.Width != Width || target.Height != Height || target.Type != PixelType.U8C3)
            throw new ArgumentException(
                $"Expected {Width}x{Height} {PixelType.U8C3}, got {target.Width}x{target.Height} {target.Type}.",
                nameof(target));

        int rowBytes = Width * 3;
        fixed (byte* srcBase = _bgr)
        {
            if (target.IsContinuous)
            {
                long total = (long)rowBytes * Height;
                Buffer.MemoryCopy(srcBase, target.Data, total, total);
            }
            else
            {
                for (int y = 0; y < Height; y++)
                    Buffer.MemoryCopy(srcBase + (long)y * rowBytes, target.Row(y), rowBytes, rowBytes);
            }
        }
    }
}

/// <summary>
/// One rectangle of a bitmap's pixels, read out once so a sampler can index it in the bitmap's
/// own coordinates.
/// </summary>
/// <remarks>
/// The alternative is <c>Bitmap.GetPixel</c>, which locks the bitmap, reads four bytes and
/// unlocks it again on every call. Sampling one subtitle line asks for around fifteen thousand
/// pixels, so this is the difference between one lock and fifteen thousand.
/// </remarks>
internal readonly struct PixelWindow
{
    private readonly byte[] _pixels;
    private readonly int _stride;
    private readonly int _bytesPerPixel;
    private readonly int _originX;
    private readonly int _originY;

    internal PixelWindow(byte[] pixels, int stride, Rectangle area)
        : this(pixels, stride, bytesPerPixel: 4, area.Left, area.Top)
    {
    }

    internal PixelWindow(byte[] pixels, int stride, int bytesPerPixel, int originX, int originY)
    {
        _pixels = pixels;
        _stride = stride;
        _bytesPerPixel = bytesPerPixel;
        _originX = originX;
        _originY = originY;
    }

    public static PixelWindow? Read(Bitmap frame, Rectangle area)
    {
        BitmapData? data = null;
        try
        {
            data = frame.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);

            int stride = area.Width * 4;
            var pixels = new byte[stride * area.Height];
            for (int y = 0; y < area.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * stride, stride);

            return new PixelWindow(pixels, stride, area);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (data is not null) frame.UnlockBits(data);
        }
    }

    /// <summary>Summed channel distance from the pixel at (x, y) to a colour, without building a colour.</summary>
    /// <param name="x">In the source bitmap's coordinates, not the window's.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Distance(int x, int y, byte r, byte g, byte b)
    {
        int i = (y - _originY) * _stride + (x - _originX) * _bytesPerPixel;
        return Math.Abs(_pixels[i + 2] - r) + Math.Abs(_pixels[i + 1] - g) + Math.Abs(_pixels[i] - b);
    }

    /// <param name="x">In the source bitmap's coordinates, not the window's.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GdiColor At(int x, int y)
    {
        int i = (y - _originY) * _stride + (x - _originX) * _bytesPerPixel;
        return GdiColor.FromArgb(255, _pixels[i + 2], _pixels[i + 1], _pixels[i]);
    }
}
