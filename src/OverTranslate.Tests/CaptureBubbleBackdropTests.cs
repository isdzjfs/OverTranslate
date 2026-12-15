using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Media.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;
using MediaColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class CaptureBubbleBackdropTests
{
    private static readonly WpfRect Line = new(40, 40, 200, 24);

    private static TranslatedBlock Block() =>
        new("source", "譯文", Line, [Line], null,
            MediaColor.FromRgb(0xFF, 0xFF, 0xFF), MediaColor.FromRgb(0, 0, 0));

    /// <summary>Black bars where the source glyphs would be, over whatever the caller painted.</summary>
    private static void Glyphs(Graphics g)
    {
        for (int x = 44; x < 236; x += 16)
            g.FillRectangle(Brushes.Black, x, 44, 9, 16);
    }

    /// <summary>A rendered surface: one flat colour, every neighbour identical.</summary>
    private static Bitmap Interface()
    {
        var frame = new Bitmap(320, 160);
        using var g = Graphics.FromImage(frame);
        g.Clear(Color.FromArgb(255, 0xE8, 0xE8, 0xE8));
        Glyphs(g);
        return frame;
    }

    /// <summary>
    /// A photographed surface: a colour ramp carrying sensor noise, so no two neighbours agree and
    /// no two colours account for the area. Both halves matter — the backdrop asks each in turn.
    /// </summary>
    private static Bitmap Photograph(int from = 60, int to = 200)
    {
        var frame = new Bitmap(320, 160);
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                int ramp = from + (to - from) * x / frame.Width;
                int noise = (x * 911 + y * 104729) % 17 - 8;
                byte level = (byte)Math.Clamp(ramp + noise, 0, 255);
                frame.SetPixel(x, y, Color.FromArgb(255,
                    level,
                    (byte)Math.Clamp(level + 12, 0, 255),
                    (byte)Math.Clamp(level - 18, 0, 255)));
            }
        }
        using var g = Graphics.FromImage(frame);
        Glyphs(g);
        return frame;
    }

    /// <summary>The plate for the block above, read back as pixels. Null when none was built.</summary>
    private static (BitmapSource Image, byte[] Pixels, int Stride, MediaColor Text)? Plate(
        Bitmap frame, MediaColor text, MediaColor? wash = null)
    {
        var backdrop = CaptureBubbleBackdrop.Create(frame, [Block()]);
        Assert.NotNull(backdrop);

        double feather = CaptureBubbleBackdrop.Feather(Line.Height);
        var area = new WpfRect(
            Line.X - feather, Line.Y - feather, Line.Width + feather * 2, Line.Height + feather * 2);
        if (backdrop!.Plate(area, wash ?? MediaColor.FromRgb(0x80, 0x90, 0x70), text, Line.Height, Line.Height) is not { } plate)
            return null;

        var image = (BitmapSource)plate.Brush.ImageSource;
        int stride = image.PixelWidth * 4;
        var pixels = new byte[stride * image.PixelHeight];
        image.CopyPixels(pixels, stride, 0);
        return (image, pixels, stride, plate.Text);
    }

    private static MediaColor At(byte[] pixels, int stride, int x, int y)
    {
        int i = y * stride + x * 4;
        return MediaColor.FromArgb(pixels[i + 3], pixels[i + 2], pixels[i + 1], pixels[i]);
    }

    /// <summary>
    /// The realtime overlay hands over the repair it already made; what it gets back has to be the
    /// backdrop the capture overlay would have built from the same frame.
    /// </summary>
    [Fact]
    public void FromRepaired_AnswersAsCreateDoesForTheSameRepair()
    {
        using var frame = new Bitmap(320, 120);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(System.Drawing.Color.FromArgb(200, 120, 40));
            Glyphs(g);
        }
        var bubble = new WpfRect(30, 30, 220, 44);
        var text = MediaColor.FromRgb(0, 0, 0);

        var created = CaptureBubbleBackdrop.Create(frame, [Block()]);
        using var repaired = OverTranslate.Services.Realtime.RealtimeCpuBackground.Repair(frame, [Block()]);
        var handed = CaptureBubbleBackdrop.FromRepaired(repaired);

        Assert.NotNull(created);
        Assert.NotNull(handed);
        Assert.Equal(created!.Card(bubble, text), handed!.Card(bubble, text));
        Assert.Equal(created.Uniformity(bubble, 24), handed.Uniformity(bubble, 24));
    }

    [Fact]
    public void Create_IsNullWithNoBlocksToRepair()
    {
        using var frame = new Bitmap(320, 160);

        Assert.Null(CaptureBubbleBackdrop.Create(frame, []));
    }

    [Fact]
    public void Feather_StaysOutsideTheBubbleEvenForTinyText()
    {
        Assert.True(CaptureBubbleBackdrop.Feather(1) >= 3);
        Assert.True(CaptureBubbleBackdrop.Feather(10_000) <= 12);
    }

    /// <summary>
    /// Nothing beats a flat card on a surface that really is flat, so no plate is offered for one.
    /// </summary>
    [Fact]
    public void Plate_IsNullOnAFlatSurfaceSoTheCallerKeepsItsCard()
    {
        using var frame = Interface();

        Assert.Null(Plate(frame, MediaColor.FromRgb(0x20, 0x20, 0x20)));
    }

    /// <summary>
    /// The case that sent this back for a second attempt: a dark application page whose text sits
    /// among crisp buttons and pills. Blurring there smears the chrome around the bubble, and the
    /// flat card — which merges into the page — is the better answer.
    /// </summary>
    [Fact]
    public void Plate_IsNullOnASharpInterfaceEvenWhereTheBubbleCoversMoreThanOneColour()
    {
        using var frame = new Bitmap(320, 160);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.FromArgb(255, 0x1F, 0x22, 0x28));
            g.FillRectangle(new SolidBrush(Color.FromArgb(255, 0x33, 0x38, 0x42)), 150, 38, 70, 28);
            g.FillRectangle(new SolidBrush(Color.FromArgb(255, 0x2A, 0x6E, 0x3F)), 32, 36, 26, 32);
            Glyphs(g);
        }

        Assert.Null(Plate(frame, MediaColor.FromRgb(0xE0, 0xE0, 0xE0)));
    }

    [Fact]
    public void Plate_IsBuiltForAPhotographedSurface()
    {
        using var frame = Photograph();

        Assert.NotNull(Plate(frame, MediaColor.FromRgb(0x10, 0x10, 0x10)));
    }

    /// <summary>
    /// The point of the whole thing: the source text is gone from the plate, so what remains can be
    /// blurred without leaving a legible smear.
    /// </summary>
    [Fact]
    public void Plate_HasNoTraceOfTheSourceText()
    {
        using var frame = Photograph();

        var plate = Plate(frame, MediaColor.FromRgb(0x10, 0x10, 0x10));
        Assert.NotNull(plate);

        var (image, pixels, stride, _) = plate!.Value;
        for (int y = image.PixelHeight / 3; y < image.PixelHeight * 2 / 3; y++)
        {
            for (int x = image.PixelWidth / 4; x < image.PixelWidth * 3 / 4; x++)
            {
                // The bars were pure black; nothing anywhere near that may survive.
                var colour = At(pixels, stride, x, y);
                Assert.True(colour.R > 0x30, $"({x},{y}) is {colour}");
            }
        }
    }

    /// <summary>
    /// A ramp across nearly the whole range, steeper than the other cases use, because the plate is
    /// blurred and washed before it is read back and only about a fifth of the surface's own
    /// gradient survives that. On the gentler default ramp what reaches the plate is twenty levels
    /// against a threshold of twenty, so the test would be measuring the property inside its own
    /// noise — and the whole line is erased and interpolated before any of this, which is one more
    /// reason not to ask a faint gradient to prove itself here.
    /// </summary>
    [Fact]
    public void Plate_KeepsTheGradientItWasCutFromRatherThanFlatteningIt()
    {
        using var frame = Photograph(8, 250);

        var plate = Plate(frame, MediaColor.FromRgb(0x10, 0x10, 0x10));
        Assert.NotNull(plate);

        var (image, pixels, stride, _) = plate!.Value;
        int middle = image.PixelHeight / 2;
        var left = At(pixels, stride, image.PixelWidth / 8, middle);
        var right = At(pixels, stride, image.PixelWidth * 7 / 8, middle);

        Assert.True(Math.Abs(left.R - right.R) > 20, $"{left} vs {right} — the plate went flat");
    }

    [Fact]
    public void Plate_IsOpaqueInTheMiddleAndFadedAtTheEdge()
    {
        using var frame = Photograph();

        var plate = Plate(frame, MediaColor.FromRgb(0x10, 0x10, 0x10));
        Assert.NotNull(plate);

        var (image, pixels, stride, _) = plate!.Value;
        Assert.Equal(255, At(pixels, stride, image.PixelWidth / 2, image.PixelHeight / 2).A);
        Assert.True(At(pixels, stride, 0, image.PixelHeight / 2).A < 40);
        Assert.True(At(pixels, stride, image.PixelWidth / 2, 0).A < 40);
    }

    /// <summary>
    /// A translation that could not be read on its plate gets a new colour, and the plate — the
    /// part that came from the picture — is left alone.
    /// </summary>
    [Fact]
    public void Plate_MovesTheTextRatherThanThePictureWhenItCannotBeRead()
    {
        using var frame = Photograph(from: 100, to: 150);
        var text = MediaColor.FromRgb(0x7A, 0x86, 0x68);

        var plate = Plate(frame, text, MediaColor.FromRgb(0x7D, 0x89, 0x6B));
        Assert.NotNull(plate);

        var (image, pixels, stride, answered) = plate!.Value;
        Assert.NotEqual(text, answered);
        for (int y = image.PixelHeight / 3; y < image.PixelHeight * 2 / 3; y++)
        {
            for (int x = image.PixelWidth / 4; x < image.PixelWidth * 3 / 4; x++)
            {
                var colour = At(pixels, stride, x, y);
                var surface = MediaColor.FromRgb(colour.R, colour.G, colour.B);
                // The plate's own target, above the flat card's: text on a picture crosses light
                // and dark parts of it, and scraping the card's minimum reads as washed out.
                Assert.True(OverlayTextColor.ContrastRatio(answered, surface) >= 4.5,
                    $"({x},{y}) is {colour}");
                // Still the range it was cut from, not washed away toward black or white.
                Assert.InRange(colour.R, 0x58, 0xA8);
            }
        }
    }

    /// <summary>
    /// A bubble at the edge of the selection reaches past the capture. The brush is stretched onto
    /// the element it fills, so a plate returned short would pull its opaque middle off the text.
    /// </summary>
    /// <summary>
    /// A plate pushed dark to carry light text used to stop at the ratio a flat card is held to,
    /// which leaves grey letters on a dark ground: legible by the number, hard to actually read.
    /// </summary>
    [Fact]
    public void Plate_TakesTheTextWellPastTheMinimumWhenMovingItIsFree()
    {
        using var frame = Photograph(from: 30, to: 90);
        var text = MediaColor.FromRgb(0x9A, 0xA2, 0x8E);

        var plate = Plate(frame, text, MediaColor.FromRgb(0x3C, 0x48, 0x2A));
        Assert.NotNull(plate);

        var (image, pixels, stride, answered) = plate!.Value;
        double worst = 21;
        for (int y = image.PixelHeight / 3; y < image.PixelHeight * 2 / 3; y++)
        {
            for (int x = image.PixelWidth / 4; x < image.PixelWidth * 3 / 4; x++)
            {
                var colour = At(pixels, stride, x, y);
                worst = Math.Min(worst, OverlayTextColor.ContrastRatio(
                    answered, MediaColor.FromRgb(colour.R, colour.G, colour.B)));
            }
        }

        Assert.True(worst >= 4.5, $"worst contrast was {worst:F2}");
    }

    /// <summary>
    /// A burned-in subtitle crossing a white shirt and the dark scene behind it. No one colour
    /// reads on both, so the plate is darkened — and the answer then has to be the white the
    /// subtitle was written in, not the grey that was the best compromise before it was darkened.
    /// </summary>
    [Fact]
    public void Plate_KeepsWhiteTextWhiteByDarkeningWhatItCrosses()
    {
        var frame = new Bitmap(320, 160);
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                int noise = (x * 911 + y * 104729) % 17 - 8;
                int level = Math.Clamp(238 - x * 204 / frame.Width + noise, 0, 255);
                frame.SetPixel(x, y, Color.FromArgb(255, level, level, Math.Clamp(level + 6, 0, 255)));
            }
        }
        using (var g = Graphics.FromImage(frame))
            Glyphs(g);

        using (frame)
        {
            var white = MediaColor.FromRgb(0xFF, 0xFF, 0xFF);
            var plate = Plate(frame, white, MediaColor.FromRgb(0x88, 0x88, 0x88));
            Assert.NotNull(plate);

            var (image, pixels, stride, answered) = plate!.Value;
            Assert.True(OverlayTextColor.RelativeLuminance(answered) > 0.6,
                $"the subtitle came back as {answered}, not a white");

            for (int y = image.PixelHeight / 3; y < image.PixelHeight * 2 / 3; y++)
            {
                for (int x = image.PixelWidth / 4; x < image.PixelWidth * 3 / 4; x++)
                {
                    var colour = At(pixels, stride, x, y);
                    Assert.True(
                        OverlayTextColor.ContrastRatio(answered,
                            MediaColor.FromRgb(colour.R, colour.G, colour.B)) >= 4.5,
                        $"({x},{y}) is {colour}");
                }
            }
        }
    }

    [Fact]
    public void Plate_IsTheFullSizeAskedForEvenWhereTheCaptureDoesNotReach()
    {
        using var frame = Photograph();
        var backdrop = CaptureBubbleBackdrop.Create(frame, [Block()]);

        var plate = backdrop!.Plate(new WpfRect(-12, -9, 120, 40),
            MediaColor.FromRgb(0x80, 0x90, 0x70), System.Windows.Media.Colors.Black, 20, 20);

        Assert.NotNull(plate);
        var image = (BitmapSource)plate!.Value.Brush.ImageSource;
        Assert.Equal(120, image.PixelWidth);
        Assert.Equal(40, image.PixelHeight);
    }

    /// <summary>
    /// The flat card takes the colour of what the bubble covers, not of the ring the capture was
    /// sampled from — so a translation that outgrows a coloured tag stops dragging the tag's
    /// colour across the page behind it.
    /// </summary>
    [Fact]
    public void Card_FollowsWhatTheBubbleCoversRatherThanWhatTheSourceLineSatOn()
    {
        using var frame = new Bitmap(320, 160);
        var tag = Color.FromArgb(255, 0xE8, 0x18, 0x5F);
        var page = Color.FromArgb(255, 0xF7, 0xF5, 0xF8);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(page);
            g.FillRectangle(new SolidBrush(tag), 36, 36, 90, 32);
            Glyphs(g);
        }

        var backdrop = CaptureBubbleBackdrop.Create(frame, [Block()]);
        var onTag = backdrop!.Card(new WpfRect(38, 38, 86, 28), MediaColor.FromRgb(0xFF, 0xFF, 0xFF));
        var outgrown = backdrop.Card(new WpfRect(38, 38, 250, 28), MediaColor.FromRgb(0xFF, 0xFF, 0xFF));

        Assert.NotNull(onTag);
        Assert.NotNull(outgrown);
        Assert.InRange(onTag!.Value.Background.R, 0xD8, 0xF8);
        Assert.InRange(onTag.Value.Background.G, 0x08, 0x38);
        // Grown well past the tag, the page is most of what is covered and the card follows it.
        Assert.InRange(outgrown!.Value.Background.G, 0xE0, 0xFF);
    }

    [Fact]
    public void Card_AnswersATextColourThatCanBeReadOnIt()
    {
        using var frame = Interface();
        var backdrop = CaptureBubbleBackdrop.Create(frame, [Block()]);

        var card = backdrop!.Card(Line, MediaColor.FromRgb(0xE4, 0xE4, 0xE4));

        Assert.NotNull(card);
        Assert.True(OverlayTextColor.ContrastRatio(card!.Value.Text, card.Value.Background)
            >= OverlayTextColor.MinimumContrast);
    }

    [Fact]
    public void Plate_IsNullForAnAreaOutsideTheCapture()
    {
        using var frame = Photograph();
        var backdrop = CaptureBubbleBackdrop.Create(frame, [Block()]);

        Assert.Null(backdrop!.Plate(
            new WpfRect(900, 900, 80, 30), System.Windows.Media.Colors.White,
            System.Windows.Media.Colors.Black, 20, 20));
    }

    [Fact]
    public void Create_MatchesFromRepairedWithoutGrainAndSharedFramePixelsBitExactly()
    {
        using var frame = Photograph(from: 40, to: 210);
        var pixels = CapturedFramePixels.FromBitmap(frame);
        Assert.NotNull(pixels);

        var fromBitmap = CaptureBubbleBackdrop.Create(frame, [Block()]);
        var fromSnapshot = CaptureBubbleBackdrop.Create(pixels!, [Block()]);
        using var repairedNoGrain = RealtimeCpuBackground.Repair(frame, [Block()], addGrain: false);
        var fromRepairedNoGrain = CaptureBubbleBackdrop.FromRepaired(repairedNoGrain);

        Assert.NotNull(fromBitmap);
        Assert.NotNull(fromSnapshot);
        Assert.NotNull(fromRepairedNoGrain);

        double feather = CaptureBubbleBackdrop.Feather(Line.Height);
        var area = new WpfRect(
            Line.X - feather, Line.Y - feather, Line.Width + feather * 2, Line.Height + feather * 2);
        var wash = MediaColor.FromRgb(0x80, 0x90, 0x70);
        var text = MediaColor.FromRgb(0x10, 0x10, 0x10);

        var pBitmap = fromBitmap!.Plate(area, wash, text, Line.Height, Line.Height);
        var pSnapshot = fromSnapshot!.Plate(area, wash, text, Line.Height, Line.Height);
        var pRepaired = fromRepairedNoGrain!.Plate(area, wash, text, Line.Height, Line.Height);

        Assert.NotNull(pBitmap);
        Assert.NotNull(pSnapshot);
        Assert.NotNull(pRepaired);
        Assert.Equal(pBitmap!.Value.Text, pSnapshot!.Value.Text);
        Assert.Equal(pBitmap.Value.Text, pRepaired!.Value.Text);
        Assert.Equal(ReadPixels(pBitmap.Value), ReadPixels(pSnapshot.Value));
        Assert.Equal(ReadPixels(pBitmap.Value), ReadPixels(pRepaired.Value));
        Assert.Equal(fromBitmap.Card(Line, text), fromSnapshot.Card(Line, text));
        Assert.Equal(fromBitmap.Card(Line, text), fromRepairedNoGrain.Card(Line, text));
    }

    [Fact]
    public void RealtimeRepair_DefaultsToAddGrainTrueAndDiffersFromNoGrainOnTexturedHole()
    {
        using var frame = Photograph(from: 50, to: 200);
        using var defaultRepair = RealtimeCpuBackground.Repair(frame, [Block()]);
        using var explicitGrain = RealtimeCpuBackground.Repair(frame, [Block()], addGrain: true);
        using var noGrain = RealtimeCpuBackground.Repair(frame, [Block()], addGrain: false);

        int diffDefaultVsExplicit = 0;
        int diffGrainVsNoGrain = 0;
        for (int y = 40; y < 68; y++)
        {
            for (int x = 40; x < 240; x++)
            {
                if (defaultRepair.GetPixel(x, y).ToArgb() != explicitGrain.GetPixel(x, y).ToArgb())
                    diffDefaultVsExplicit++;
                if (explicitGrain.GetPixel(x, y).ToArgb() != noGrain.GetPixel(x, y).ToArgb())
                    diffGrainVsNoGrain++;
            }
        }

        Assert.Equal(0, diffDefaultVsExplicit);
        Assert.True(diffGrainVsNoGrain > 0, "Expected textured repair with grain to differ from addGrain: false.");
    }

    [Fact]
    public void Plate_CacheReusesFrozenBrushAcrossIdenticalAndConcurrentCalls()
    {
        using var frame = Photograph();
        var backdrop = CaptureBubbleBackdrop.Create(frame, [Block()]);
        Assert.NotNull(backdrop);

        double feather = CaptureBubbleBackdrop.Feather(Line.Height);
        var area = new WpfRect(
            Line.X - feather, Line.Y - feather, Line.Width + feather * 2, Line.Height + feather * 2);
        var wash = MediaColor.FromRgb(0x80, 0x90, 0x70);
        var text = MediaColor.FromRgb(0x10, 0x10, 0x10);

        // Concurrent calls from background MTA threads (simulating OverlayWindow Parallel.For).
        var concurrentResults = new CaptureBubblePlate?[16];
        Parallel.For(0, concurrentResults.Length, i =>
        {
            var r = i % 2 == 0 ? area : new WpfRect(area.X + 4, area.Y + 2, area.Width, area.Height);
            concurrentResults[i] = backdrop!.Plate(r, wash, text, Line.Height, Line.Height);
        });

        Assert.Equal(2, backdrop!.CachedPlateCount);
        var first = concurrentResults[0];
        var second = concurrentResults[1];
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.True(first!.Value.Brush.IsFrozen);
        Assert.True(((BitmapSource)first.Value.Brush.ImageSource).IsFrozen);

        var expectedEvenPixels = ReadPixels(first.Value);
        var expectedOddPixels = ReadPixels(second!.Value);
        for (int i = 0; i < concurrentResults.Length; i++)
        {
            Assert.NotNull(concurrentResults[i]);
            Assert.Equal(i % 2 == 0 ? expectedEvenPixels : expectedOddPixels, ReadPixels(concurrentResults[i]!.Value));
        }

        // Subsequent call hits the cache and returns the exact same frozen ImageBrush instance.
        var cachedHit = backdrop.Plate(area, wash, text, Line.Height, Line.Height);
        Assert.NotNull(cachedHit);
        Assert.Same(first.Value.Brush, cachedHit!.Value.Brush);
        Assert.Equal(2, backdrop.CachedPlateCount);

        // Verify the frozen brush built on a background thread can be attached to a WPF Border on STA.
        Exception? staError = null;
        var sta = new Thread(() =>
        {
            try
            {
                var border = new System.Windows.Controls.Border { Background = cachedHit.Value.Brush };
                Assert.Same(cachedHit.Value.Brush, border.Background);
            }
            catch (Exception ex) { staError = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        Assert.Null(staError);
    }

    [Fact]
    public void Plate_CachesNullForFlatSurfaceAndValueMatchesTiltedShapes()
    {
        using var flatFrame = Interface();
        var flatBackdrop = CaptureBubbleBackdrop.Create(flatFrame, [Block()]);
        Assert.NotNull(flatBackdrop);

        double feather = CaptureBubbleBackdrop.Feather(Line.Height);
        var flatArea = new WpfRect(
            Line.X - feather, Line.Y - feather, Line.Width + feather * 2, Line.Height + feather * 2);
        Assert.Null(flatBackdrop!.Plate(flatArea, MediaColor.FromRgb(0xE8, 0xE8, 0xE8), MediaColor.FromRgb(0x20, 0x20, 0x20), Line.Height, Line.Height));
        Assert.Equal(1, flatBackdrop.CachedPlateCount);
        Assert.Null(flatBackdrop.Plate(flatArea, MediaColor.FromRgb(0xE8, 0xE8, 0xE8), MediaColor.FromRgb(0x20, 0x20, 0x20), Line.Height, Line.Height));
        Assert.Equal(1, flatBackdrop.CachedPlateCount);

        // Tilted shape cache hits across distinct Point[] array instances and survives caller mutation.
        using var photo = Photograph();
        var photoBackdrop = CaptureBubbleBackdrop.Create(photo, [Block()]);
        Assert.NotNull(photoBackdrop);

        WpfPoint[] MakeQuad() => [new(48, 36), new(230, 48), new(226, 72), new(44, 60)];
        var quadA = MakeQuad();
        var tiltedArea = TiltedText.Enclosing(quadA);
        tiltedArea.Inflate(feather, feather);

        var p1 = photoBackdrop!.Plate(tiltedArea, MediaColor.FromRgb(0x80, 0x90, 0x70), MediaColor.FromRgb(0x10, 0x10, 0x10), Line.Height, Line.Height, [quadA]);
        Assert.NotNull(p1);
        Assert.Equal(1, photoBackdrop.CachedPlateCount);

        // Mutate caller's array; cache key must have snapshotted the points cleanly.
        quadA[0] = new WpfPoint(999, 999);
        var p2 = photoBackdrop.Plate(tiltedArea, MediaColor.FromRgb(0x80, 0x90, 0x70), MediaColor.FromRgb(0x10, 0x10, 0x10), Line.Height, Line.Height, [MakeQuad()]);
        Assert.NotNull(p2);
        Assert.Same(p1!.Value.Brush, p2!.Value.Brush);
        Assert.Equal(1, photoBackdrop.CachedPlateCount);
    }

    [Fact]
    public void TiltedFade_PrecomputedPolygonLoopMatchesTiltedTextDepthExactly()
    {
        using var photo = Photograph(from: 40, to: 220);
        var backdrop = CaptureBubbleBackdrop.Create(photo, [Block()]);
        Assert.NotNull(backdrop);

        double feather = CaptureBubbleBackdrop.Feather(Line.Height);
        WpfPoint[] quad1 = [new(52, 34), new(215, 50), new(210, 74), new(47, 58)];
        // Include a second polygon and a degenerate zero-area polygon to test multi-polygon max & edge handling.
        WpfPoint[] quad2 = [new(120, 42), new(245, 38), new(248, 66), new(123, 70)];
        WpfPoint[] degenerate = [new(10, 10), new(20, 10), new(30, 10)];
        IReadOnlyList<WpfPoint[]> shape = [quad1, quad2, degenerate];

        var area = TiltedText.Enclosing(quad1.Concat(quad2));
        area.Inflate(feather, feather);
        var plate = backdrop!.Plate(area, MediaColor.FromRgb(0x80, 0x90, 0x70), MediaColor.FromRgb(0x10, 0x10, 0x10), Line.Height, Line.Height, shape);
        Assert.NotNull(plate);

        var image = (BitmapSource)plate!.Value.Brush.ImageSource;
        Assert.Equal(System.Windows.Media.PixelFormats.Bgra32, image.Format);
        int width = image.PixelWidth, height = image.PixelHeight;
        var pixels = ReadPixels(plate.Value);
        int left = (int)Math.Floor(area.X);
        int top = (int)Math.Floor(area.Y);

        int opaque = 0, transparent = 0, feathered = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double expectedDepth = shape.Max(poly => TiltedText.Depth(poly, left + x + 0.5, top + y + 0.5));
                byte expectedAlpha = expectedDepth >= 0 ? (byte)255
                    : feather <= 0 || -expectedDepth >= feather ? (byte)0
                    : (byte)Math.Round(255 * ((feather + expectedDepth) / feather) * ((feather + expectedDepth) / feather) * (3 - 2 * ((feather + expectedDepth) / feather)));
                byte actualAlpha = pixels[(y * width + x) * 4 + 3];
                Assert.Equal(expectedAlpha, actualAlpha);

                if (actualAlpha == 255) opaque++;
                else if (actualAlpha == 0) transparent++;
                else feathered++;
            }
        }

        Assert.True(opaque > 0 && transparent > 0 && feathered > 0,
            $"Expected opaque ({opaque}), feathered ({feathered}), and transparent ({transparent}) pixels.");
    }

    [Theory]
    [InlineData("U8C1", 0, 0, 0, 0)]
    [InlineData("U8C3", 0, 0, 0, 0)]
    [InlineData("F32C1", 0, 0, 0, 0)]
    [InlineData("F32C3", 0, 0, 0, 0)]
    [InlineData("U8C1", 3, 5, 2, 4)]
    [InlineData("U8C3", 4, 2, 7, 3)]
    [InlineData("F32C1", 2, 3, 5, 1)]
    [InlineData("F32C3", 1, 4, 2, 6)]
    public void PadReplicate_MatchesScalarReferenceAcrossAllPixelTypesAndPadding(
        string typeName, int top, int bottom, int left, int right)
    {
        var type = Enum.Parse<PixelType>(typeName);
        using var parent = ImageBuffer.Uninitialized(29, 21, type);
        int pixelSize = type.PixelSize();
        for (int y = 0; y < parent.Height; y++)
        {
            var row = parent.RowSpan(y);
            for (int i = 0; i < row.Length; i++)
                row[i] = (byte)((y * 37 + i * 13 + 7) & 0xFF);
        }

        // Exercise a non-contiguous sub-view as well as full buffer.
        using var view = new ImageBuffer(parent, new Rectangle(3, 2, 17, 13));
        using var padded = Channels.PadReplicate(view, top, bottom, left, right);

        Assert.Equal(view.Width + left + right, padded.Width);
        Assert.Equal(view.Height + top + bottom, padded.Height);
        Assert.Equal(type, padded.Type);

        for (int y = 0; y < padded.Height; y++)
        {
            int sy = Math.Clamp(y - top, 0, view.Height - 1);
            var srcRow = view.RowSpan(sy);
            var dstRow = padded.RowSpan(y);
            for (int x = 0; x < padded.Width; x++)
            {
                int sx = Math.Clamp(x - left, 0, view.Width - 1);
                for (int b = 0; b < pixelSize; b++)
                    Assert.Equal(srcRow[sx * pixelSize + b], dstRow[x * pixelSize + b]);
            }
        }
    }

    [Fact]
    public void CpuHoleRepair_ParallelStructuredTilesAndCroppedRepairReducedMatchSerialDeterministically()
    {
        // Multi-tile textured frame with both thin strokes (full tiles) and a thick block (reduced tiles),
        // positioned well away from the outer edges so RepairReduced crops to the holes' bounding box.
        const int width = 640, height = 420;
        using var source = ImageBuffer.Uninitialized(width, height, PixelType.U8C3);
        for (int y = 0; y < height; y++)
        {
            var row = source.RowSpan(y);
            for (int x = 0; x < width; x++)
            {
                int wave = ((x * 5 + y * 3) % 40) - 20;
                row[x * 3] = (byte)Math.Clamp(80 + x / 6 + wave, 0, 255);
                row[x * 3 + 1] = (byte)Math.Clamp(110 + y / 5 - wave, 0, 255);
                row[x * 3 + 2] = (byte)Math.Clamp(140 + (x + y) / 10 + wave / 2, 0, 255);
            }
        }

        using var mask = new ImageBuffer(width, height, PixelType.U8C1);
        // Several thin bars spanning multiple 96x96 tiles (full-res Navier-Stokes).
        for (int x = 80; x < 540; x += 24)
        {
            using var bar = new ImageBuffer(mask, new Rectangle(x, 70, 5, 22));
            bar.SetTo(255);
        }
        // Thick hole forcing RepairReduced fallback (radius > 5).
        using (var thick = new ImageBuffer(mask, new Rectangle(220, 200, 48, 36)))
            thick.SetTo(255);

        int previousThreads = ParallelRows.Threads;
        try
        {
            ParallelRows.Threads = 1;
            using var serial = CpuHoleRepair.Repair(source, mask, addGrain: false);

            ParallelRows.Threads = 4;
            using var parallel = CpuHoleRepair.Repair(source, mask, addGrain: false);

            Assert.True(serial.FullTiles >= 2, $"Expected multiple full tiles, got {serial.FullTiles}");
            Assert.True(serial.ReducedTiles >= 1, $"Expected at least one reduced tile, got {serial.ReducedTiles}");
            Assert.Equal(serial.FullTiles, parallel.FullTiles);
            Assert.Equal(serial.ReducedTiles, parallel.ReducedTiles);

            for (int y = 0; y < height; y++)
                Assert.True(serial.Image.RowSpan(y).SequenceEqual(parallel.Image.RowSpan(y)), $"Row {y} differed.");

            // Pixels outside the mask must remain completely untouched.
            for (int y = 0; y < height; y++)
            {
                var srcRow = source.RowSpan(y);
                var outRow = parallel.Image.RowSpan(y);
                var maskRow = mask.RowSpan(y);
                for (int x = 0; x < width; x++)
                {
                    if (maskRow[x] != 0) continue;
                    Assert.Equal(srcRow[x * 3], outRow[x * 3]);
                    Assert.Equal(srcRow[x * 3 + 1], outRow[x * 3 + 1]);
                    Assert.Equal(srcRow[x * 3 + 2], outRow[x * 3 + 2]);
                }
            }
        }
        finally
        {
            ParallelRows.Threads = previousThreads;
        }
    }

    private static byte[] ReadPixels(CaptureBubblePlate plate)
    {
        var image = (BitmapSource)plate.Brush.ImageSource;
        int stride = image.PixelWidth * 4;
        var pixels = new byte[stride * image.PixelHeight];
        image.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}
