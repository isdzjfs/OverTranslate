using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using Xunit;
using MediaColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class SourceTextColorSamplerTests
{
    [Fact]
    public void Sample_ReadsTheRingAroundTheBoxAsBackgroundAndTheMajorityGlyphColourInside()
    {
        using var frame = new Bitmap(80, 40);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.FromArgb(255, 24, 28, 34));
            g.FillRectangle(Brushes.White, 20, 12, 30, 12);
            using var highlight = new SolidBrush(Color.FromArgb(255, 255, 220, 0));
            g.FillRectangle(highlight, 50, 12, 10, 12);
        }

        var sample = SourceTextColorSampler.Sample(frame, new System.Windows.Rect(20, 12, 40, 12));

        Assert.NotNull(sample);
        Assert.Equal(System.Windows.Media.Color.FromRgb(24, 28, 34), sample!.Value.Background);
        Assert.Equal(System.Windows.Media.Color.FromRgb(255, 255, 255), sample.Value.Text);
    }

    [Fact]
    public void Sample_HasNoTextColourWhenNothingInsideStandsOutFromTheBackground()
    {
        using var frame = new Bitmap(80, 40);
        using (var g = Graphics.FromImage(frame))
            g.Clear(Color.FromArgb(255, 120, 120, 120));

        var sample = SourceTextColorSampler.Sample(frame, new System.Windows.Rect(20, 12, 40, 12));

        Assert.NotNull(sample);
        Assert.Null(sample!.Value.Text);
    }

    [Fact]
    public void Sample_IsNullForABoxOutsideTheFrame()
    {
        using var frame = new Bitmap(80, 40);

        Assert.Null(SourceTextColorSampler.Sample(frame, new System.Windows.Rect(100, 50, 20, 10)));
    }

    [Fact]
    public void ForCaptureOverlay_KeepsWhiteCaptionOnAPaleCardLegible()
    {
        using var frame = new Bitmap(120, 60);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.FromArgb(255, 0xC8, 0xC8, 0xC8));
            g.FillRectangle(Brushes.White, 30, 20, 60, 16);
        }

        var (background, text) = SourceTextColorSampler.ForCaptureOverlay(
            frame, new System.Windows.Rect(30, 20, 60, 16));

        Assert.Equal(System.Windows.Media.Color.FromRgb(0xC8, 0xC8, 0xC8), background);
        Assert.True(OverlayTextColor.ContrastRatio(text, background) >= OverlayTextColor.MinimumContrast);
    }

    [Fact]
    public void ForCaptureOverlay_FallsBackToBlackOnWhiteWhenTheBoxIsOutsideTheFrame()
    {
        using var frame = new Bitmap(80, 40);

        var (background, text) = SourceTextColorSampler.ForCaptureOverlay(
            frame, new System.Windows.Rect(100, 50, 20, 10));

        Assert.Equal(System.Windows.Media.Colors.White, background);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0, 0, 0), text);
    }

    [Theory]
    [InlineData(PixelFormat.Format32bppArgb)]
    [InlineData(PixelFormat.Format24bppRgb)]
    public void ForCaptureOverlay_SharedPixelsParallelMatchesBitmapPathExactly(PixelFormat format)
    {
        using var frame = new Bitmap(520, 360, format);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.FromArgb(255, 240, 240, 244));

            // Block 0: dark panel with 3-line paragraph (exercises CaptureBackgroundColor.BetweenLines).
            using (var panelBrush = new SolidBrush(Color.FromArgb(255, 34, 52, 78)))
                g.FillRectangle(panelBrush, 20, 20, 220, 125);
            for (int i = 0; i < 3; i++)
                g.FillRectangle(Brushes.White, 34, 34 + i * 36, 190, 18);

            // Block 1: white outlined text over mid-tone background (exercises TextLayerReader.Enclosed ArrayPool BFS).
            using (var sceneBrush = new SolidBrush(Color.FromArgb(255, 150, 120, 90)))
                g.FillRectangle(sceneBrush, 260, 20, 240, 90);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = new GraphicsPath())
            using (var family = new FontFamily("Arial"))
            {
                path.AddString("HELLO", family, (int)FontStyle.Bold, 34, new PointF(280, 42), StringFormat.GenericTypographic);
                using var pen = new Pen(Color.Black, 8) { LineJoin = LineJoin.Round };
                g.DrawPath(pen, path);
                g.FillPath(Brushes.White, path);
            }
            g.SmoothingMode = SmoothingMode.Default;

            // Block 2: white balloon over black background (exercises Plate detection).
            g.FillRectangle(Brushes.Black, 20, 175, 220, 95);
            g.FillEllipse(Brushes.White, 26, 181, 208, 83);
            g.FillRectangle(Brushes.Black, 50, 208, 160, 24);

            // Block 3: tilted card region.
            using (var cardBrush = new SolidBrush(Color.FromArgb(255, 225, 205, 155)))
                g.FillRectangle(cardBrush, 270, 140, 210, 90);
            using (var inkBrush = new SolidBrush(Color.FromArgb(255, 42, 26, 18)))
                g.FillRectangle(inkBrush, 310, 170, 130, 24);

            // Block 4: vertical columns on tinted panel.
            using (var vertPanel = new SolidBrush(Color.FromArgb(255, 45, 70, 58)))
                g.FillRectangle(vertPanel, 270, 245, 210, 100);
            for (int c = 0; c < 3; c++)
                g.FillRectangle(Brushes.White, 290 + c * 42, 260, 18, 70);
        }

        WpfRect[] paragraphLines =
        [
            new(34, 34, 190, 18),
            new(34, 70, 190, 18),
            new(34, 106, 190, 18),
        ];
        WpfRect[] verticalColumns =
        [
            new(290, 260, 18, 70),
            new(332, 260, 18, 70),
            new(374, 260, 18, 70),
        ];
        WpfPoint[] tiltQuad = [new(310, 165), new(440, 175), new(438, 205), new(308, 195)];
        var tilt = new TiltedText(4.5, false, new WpfPoint(374, 185), new WpfRect(310, 168, 130, 32), [tiltQuad]);

        var blocks = new List<TranslatedBlock>
        {
            new("para", "段", new WpfRect(34, 34, 190, 90), paragraphLines),
            new("HELLO", "你好", new WpfRect(278, 42, 185, 38), [new WpfRect(278, 42, 185, 38)]),
            new("balloon", "氣泡", new WpfRect(36, 190, 188, 64)),
            new("tilted", "斜", new WpfRect(308, 165, 132, 40)) { Tilt = tilt },
            new("vert", "豎", new WpfRect(290, 260, 102, 70), verticalColumns) { RunsAcross = false },
            new("outside", "外", new WpfRect(900, 900, 40, 20)),
        };

        // Reference sequential Bitmap path.
        var expectedHorizontal = blocks.Select(b =>
        {
            var (bg, fg) = b.Tilt is { } t
                ? SourceTextColorSampler.ForCaptureOverlay(frame, t.SampleArea)
                : SourceTextColorSampler.ForCaptureOverlay(frame, b.Bounds, b.SourceLineBounds, false);
            return b with { BackgroundColor = bg, TextColor = fg };
        }).ToList();

        var expectedVertical = blocks.Select(b =>
        {
            var (bg, fg) = b.Tilt is { } t
                ? SourceTextColorSampler.ForCaptureOverlay(frame, t.SampleArea)
                : SourceTextColorSampler.ForCaptureOverlay(frame, b.Bounds, b.SourceLineBounds, !b.RunsAcross);
            return b with { BackgroundColor = bg, TextColor = fg };
        }).ToList();

        var pixels = CapturedFramePixels.FromBitmap(frame);
        Assert.NotNull(pixels);

        // Run parallel multi-block sampling AND CaptureBubbleBackdrop.Create concurrently against the same snapshot!
        List<TranslatedBlock>? actualHorizontal = null;
        List<TranslatedBlock>? actualVertical = null;
        CaptureBubbleBackdrop? backdrop = null;
        Parallel.Invoke(
            () => actualHorizontal = SourceTextColorSampler.ForCaptureOverlay(pixels!, blocks, vertical: false),
            () => actualVertical = SourceTextColorSampler.ForCaptureOverlay(pixels!, blocks, vertical: true),
            () => backdrop = CaptureBubbleBackdrop.Create(pixels!, blocks));

        Assert.NotNull(backdrop);
        Assert.Equal(expectedHorizontal.Count, actualHorizontal!.Count);
        Assert.Equal(expectedVertical.Count, actualVertical!.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            Assert.Equal(expectedHorizontal[i].OriginalText, actualHorizontal[i].OriginalText);
            Assert.Equal(expectedHorizontal[i].BackgroundColor, actualHorizontal[i].BackgroundColor);
            Assert.Equal(expectedHorizontal[i].TextColor, actualHorizontal[i].TextColor);

            Assert.Equal(expectedVertical[i].OriginalText, actualVertical[i].OriginalText);
            Assert.Equal(expectedVertical[i].BackgroundColor, actualVertical[i].BackgroundColor);
            Assert.Equal(expectedVertical[i].TextColor, actualVertical[i].TextColor);
        }

        // Also verify reusablePrevious short-circuits matching blocks while sampling changed ones.
        var sentinelBg = MediaColor.FromRgb(11, 22, 33);
        var sentinelFg = MediaColor.FromRgb(222, 233, 244);
        var previous = new List<TranslatedBlock>(actualHorizontal)
        {
            [0] = actualHorizontal[0] with { BackgroundColor = sentinelBg, TextColor = sentinelFg },
            [1] = actualHorizontal[1] with { OriginalText = "CHANGED", BackgroundColor = sentinelBg, TextColor = sentinelFg },
        };

        var reused = SourceTextColorSampler.ForCaptureOverlay(
            pixels!, blocks, vertical: false, reusablePrevious: previous, previousVertical: false);
        Assert.Equal(sentinelBg, reused[0].BackgroundColor);
        Assert.Equal(sentinelFg, reused[0].TextColor);
        Assert.Equal(expectedHorizontal[1].BackgroundColor, reused[1].BackgroundColor);
        Assert.Equal(expectedHorizontal[1].TextColor, reused[1].TextColor);
    }
}
