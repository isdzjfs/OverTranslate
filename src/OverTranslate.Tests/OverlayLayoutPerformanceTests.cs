using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using OverTranslate.Layout;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Views.Capture;
using OverTranslate.Views.Overlay;
using Xunit;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using MediaPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;

namespace OverTranslate.Tests;

/// <summary>
/// Regression and equivalence tests for Batch 2 overlay layout &amp; rendering optimizations:
/// S6-01 (FindLargestGroupedFontSize binary search + short-circuit + baseline cache),
/// S6-02 (AcrossInColumnsLayout cross-pass caching + binary search),
/// S5-02 UI-side (parallel CaptureBubbleBackdrop.Plate synthesis + BuildDebugBoxes early-exit),
/// and S6-05 (IndicatorCanvas hosted on ScreenCaptureWindow + explicit spinner animation stop).
/// </summary>
public class OverlayLayoutPerformanceTests
{
    private const double BubbleVerticalPadding = 6;
    private const double SingleLineAbsoluteMinFontSize = 9.5;
    private const double GroupedEmergencyMinFontSize = 7.0;

    // ── S6-01: Baseline "Ag" linearity & FindLargestGroupedFontSize ──────────

    [Theory]
    [InlineData("Segoe UI", 1.0)]
    [InlineData("Segoe UI", 1.25)]
    [InlineData("Microsoft YaHei", 1.0)]
    [InlineData("Microsoft YaHei", 1.5)]
    [InlineData("Microsoft JhengHei", 1.25)]
    [InlineData("Arial", 2.0)]
    public void BaselineAgLineHeightCache_MatchesExactFormattedTextAndReusesCachedEntries(string fontName, double dpi)
    {
        OnSta(() =>
        {
            var window = new OverlayWindow([], [], 0, 0, 400, 300, "EN", "ZH-HANT", false);
            try
            {
                var type = typeof(OverlayWindow);
                type.GetField("_dpiY", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, dpi);
                var cache = (Dictionary<(Typeface, double, double), double>)
                    type.GetField("_baselineLineHeightCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

                var typeface = new Typeface(
                    new MediaFontFamily(fontName), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

                double[] sizes = [7.0, 9.5, 14.0, 22.5, 36.0];
                foreach (double size in sizes)
                {
                    double exact = MeasureSingleLine("Ag", typeface, size, dpi).Height;
                    double first = window.MeasureBaselineLineHeight(typeface, size);
                    double second = window.MeasureBaselineLineHeight(typeface, size);
                    Assert.Equal(exact, first);
                    Assert.Equal(exact, second);
                }

                Assert.Equal(sizes.Length, cache.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("EN", "ZH-HANT", "這是一段很長的繁體中文翻譯文字，用來測試多行折行字號搜尋在二分與線性掃描之間是否完全一致。", 28.0, 160.0, 3, 95.0)]
    [InlineData("EN", "ZH-HANS", "这把Excalibur的攻击力是+250，暴击率12.5%，面对Boss时会自动触发双倍伤害。", 32.0, 140.0, 4, 120.0)]
    [InlineData("JA", "EN", "I really did not think you would actually come back here after everything that happened yesterday.", 26.0, 180.0, 3, 90.0)]
    [InlineData("JA", "EN", "Supercalifragilisticexpialidocious and some extra words to force emergency shrinking!", 30.0, 95.0, int.MaxValue, 52.0)]
    [InlineData("EN", "ZH-HANT", "“如果你知道的話，”嗯……這件事其實沒那麼簡單，我們還得再仔細確認一次才行。", 38.95, 176.0, 3, 180.0)]
    [InlineData("EN", "ZH-HANT", "短短的譯文", 22.0, 260.0, 2, 120.0)]
    [InlineData("EN", "EN", "Line one\nLine two that is much longer and needs wrapping inside a narrow box", 24.0, 120.0, 3, 80.0)]
    [InlineData("EN", "FA", "خب، پس از این به بعد همان‌طور که قبلاً درباره‌اش صحبت کردیم، کارها را یکی‌یکی انجام می‌دهیم.", 24.0, 170.0, int.MaxValue, 78.0)]
    public void FindLargestGroupedFontSize_MatchesLinearScanAndReducesMeasurements(
        string sourceLang, string targetLang, string text,
        double preferredFontSize, double maxTextWidth, int maxLineCount, double maxBorderHeight)
    {
        OnSta(() =>
        {
            var font = CaptureTranslationFont.Resolve("", targetLang);
            var weight = TranslatedTextFont.WeightFor(targetLang);
            var typeface = new Typeface(font, FontStyles.Normal, weight, FontStretches.Normal);
            var direction = TextDirection.Of(text, targetLang);
            var linearMeasure = new WrappedTextMeasure();
            var fastMeasure = new WrappedTextMeasure();

            int linearCalls = 0;
            double referenceSize = ReferenceLinearGroupedFontSize(
                text, typeface, preferredFontSize, SingleLineAbsoluteMinFontSize,
                maxTextWidth, maxLineCount, maxBorderHeight, direction, linearMeasure, ref linearCalls);

            int fastWrappedCalls = 0;
            int fastSingleLineCalls = 0;
            int fastBaselineCalls = 0;
            var baselineCache = new Dictionary<double, double>();

            var (fastFontSize, fastWrapped) = OverlayWindow.FindLargestGroupedFontSizeCore(
                preferredFontSize,
                SingleLineAbsoluteMinFontSize,
                GroupedEmergencyMinFontSize,
                maxLineCount,
                maxBorderHeight,
                maxTextWidth,
                size =>
                {
                    fastWrappedCalls++;
                    return fastMeasure.Measure(text, typeface, size, maxTextWidth, flowDirection: direction);
                },
                size =>
                {
                    fastSingleLineCalls++;
                    return MeasureSingleLine(text, typeface, size, 1.0, direction).Width;
                },
                size =>
                {
                    if (!baselineCache.TryGetValue(size, out double h))
                    {
                        fastBaselineCalls++;
                        h = MeasureSingleLine("Ag", typeface, size, 1.0).Height;
                        baselineCache[size] = h;
                    }
                    return h;
                });

            Assert.Equal(referenceSize, fastFontSize);

            // The returned wrapped size must match a fresh measurement at the winning font size,
            // proving callers can reuse it without re-measuring a 3rd time.
            var expectedWrapped = linearMeasure.Measure(text, typeface, fastFontSize, maxTextWidth, flowDirection: direction);
            Assert.Equal(expectedWrapped.Width, fastWrapped.Width, 3);
            Assert.Equal(expectedWrapped.Height, fastWrapped.Height, 3);

            // Unbounded line count must completely skip single-line & baseline estimation.
            if (maxLineCount == int.MaxValue)
            {
                Assert.Equal(0, fastSingleLineCalls);
                Assert.Equal(0, fastBaselineCalls);
            }

            int totalFastCalls = fastWrappedCalls + fastSingleLineCalls + fastBaselineCalls;
            Assert.True(totalFastCalls <= linearCalls,
                $"Expected fast ({totalFastCalls}) <= linear ({linearCalls})");

            // When preferred size does not fit immediately and has a meaningful step range,
            // binary search + short-circuit should slash total calls dramatically.
            if (preferredFontSize - referenceSize >= 5.0)
            {
                Assert.True(totalFastCalls * 2 < linearCalls,
                    $"Expected >50% reduction: fast={totalFastCalls} vs linear={linearCalls} (source={sourceLang}->{targetLang})");
            }

            // Also verify the real OverlayWindow instance method returns the exact same result.
            var window = new OverlayWindow([], [], 0, 0, 800, 600, sourceLang, targetLang, false);
            try
            {
                var (windowFontSize, windowWrapped) = window.FindLargestGroupedFontSize(
                    text, typeface, preferredFontSize, SingleLineAbsoluteMinFontSize,
                    maxTextWidth, maxLineCount, maxBorderHeight);
                Assert.Equal(referenceSize, windowFontSize);
                Assert.Equal(expectedWrapped.Height, windowWrapped.Height, 3);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(20, 10)] // Glitch right at the initial binary search midpoint
    [InlineData(20, 14)] // Glitch deeper inside the fitting region
    [InlineData(20, 20)] // Glitch right at the bottom boundary of the range (maxStep)
    [InlineData(30, 8)]  // Glitch just after the true first fitting step
    public void FindLargestGroupedFontSizeCore_MonotonicityGuardSurvivesIsolatedHintingDip(
        int totalSteps, int glitchStep)
    {
        const double start = 25.0;
        double min = start - totalSteps * 0.5;
        int trueFirstFittingStep = Math.Min(6, glitchStep - 1);

        // Synthetic non-monotonic height: fits for all steps >= trueFirstFittingStep EXCEPT an
        // isolated 1-step dip at glitchStep (simulating a DirectWrite hinting wrap transition).
        const double maxBorderHeight = 100.0;
        WpfSize Measure(double size)
        {
            int step = (int)Math.Round((start - size) / 0.5);
            bool fits = step >= trueFirstFittingStep && step != glitchStep;
            return new WpfSize(100, fits ? 80 : 120);
        }

        // Reference linear scan from start down to min.
        double expected = GroupedEmergencyMinFontSize;
        for (double size = start; size >= min; size -= 0.5)
        {
            if (Measure(size).Height + BubbleVerticalPadding <= maxBorderHeight)
            {
                expected = size;
                break;
            }
        }

        var (actual, _) = OverlayWindow.FindLargestGroupedFontSizeCore(
            start, min, GroupedEmergencyMinFontSize, int.MaxValue, maxBorderHeight, 100,
            Measure, _ => 200, _ => 16);

        Assert.Equal(expected, actual);
    }

    // ── S6-02: AcrossInColumnsLayout caching + binary search ─────────────────

    [Fact]
    public void AcrossInColumnsLayout_MatchesUncachedLinearScanAndSlashesMeasureCalls()
    {
        const string longSentence =
            "I really did not think you would actually come back here after the storm ended " +
            "and everyone in the village had already given up waiting for the ship to return.";
        const string germanCompound =
            "Donaudampfschifffahrtsgesellschaftskapitän kommt wirklich bald zurück nach Hause.";

        var cases = new (string Text, double W, double H, double Pref, double Read, double Emerg, AcrossInColumnsRoom Room, bool KeepSize)[]
        {
            (longSentence, 34, 240, 26, 9.5, 7, new(40, 40, 0), false),
            (longSentence, 30, 120, 28, 9.5, 7, new(30, 30, 40), false),
            (longSentence, 30, 60, 24, 9.5, 7, AcrossInColumnsRoom.None, false),
            (germanCompound, 40, 260, 26, 9.5, 7, new(25, 25, 0), false),
            (germanCompound, 50, 260, 26, 9.5, 7, new(150, 150, 0), false),
            ("Yesterday's thoughts still linger in my mind.", 52, 400, 16, 9.5, 7, AcrossInColumnsRoom.None, false),
            (longSentence, 30, 120, 24, 9.5, 7, new(200, 200, 0), true),
            ("What?", 30, 300, 24, 9.5, 7, new(200, 200, 200), false),
            ("the the the the the the really really actually actually", 34, 220, 26, 9.5, 7, new(35, 35, 0), false),
        };

        int totalLinearCalls = 0;
        int totalFastCalls = 0;

        foreach (var c in cases)
        {
            int linearCalls = 0;
            var expected = ReferenceLinearAcrossFit(
                c.Text, c.W, c.H, c.Pref, c.Read, c.Emerg, c.Room,
                (part, size, width) => { linearCalls++; return Mono(part, size, width); },
                c.KeepSize);

            int fastCalls = 0;
            var actual = AcrossInColumnsLayout.Fit(
                c.Text, c.W, c.H, c.Pref, c.Read, c.Emerg, c.Room,
                (part, size, width) => { fastCalls++; return Mono(part, size, width); },
                c.KeepSize);

            Assert.Equal(expected.FontSize, actual.FontSize, 6);
            Assert.Equal(expected.Left, actual.Left, 6);
            Assert.Equal(expected.Top, actual.Top, 6);
            Assert.Equal(expected.Width, actual.Width, 6);
            Assert.Equal(expected.Height, actual.Height, 6);

            totalLinearCalls += linearCalls;
            totalFastCalls += fastCalls;
        }

        // Across realistic multi-pass vertical-to-horizontal cases, caching + binary search should
        // eliminate >85% of total measurement calls.
        Assert.True(totalFastCalls * 7 < totalLinearCalls,
            $"Expected >85% call reduction: fast={totalFastCalls} vs linear={totalLinearCalls}");
    }

    [Theory]
    [InlineData("EN", "I really did not think you would actually come back here after everything happened.")]
    [InlineData("DE", "Donaudampfschifffahrtsgesellschaftskapitän kommt wirklich bald zurück.")]
    [InlineData("RU", "Я правда не думал, что ты действительно вернёшься сюда после всего этого.")]
    public void AcrossInColumnsLayout_MatchesLinearScanWithRealWpfTextMeasure(string target, string text)
    {
        OnSta(() =>
        {
            var font = CaptureTranslationFont.Resolve("", target);
            var typeface = new Typeface(font, FontStyles.Normal, TranslatedTextFont.WeightFor(target), FontStretches.Normal);
            var direction = TextDirection.Of(text, target);
            var linearWrapped = new WrappedTextMeasure();
            var fastWrapped = new WrappedTextMeasure();
            var room = new AcrossInColumnsRoom(45, 45, 30);

            int linearCalls = 0;
            var expected = ReferenceLinearAcrossFit(
                text, 34, 240, 26, 9.5, 7, room,
                (part, size, width) =>
                {
                    linearCalls++;
                    return width is { } w
                        ? linearWrapped.Measure(part, typeface, size, w, flowDirection: direction)
                        : MeasureSingleLine(part, typeface, size, 1.0, direction);
                });

            int fastCalls = 0;
            var actual = AcrossInColumnsLayout.Fit(
                text, 34, 240, 26, 9.5, 7, room,
                (part, size, width) =>
                {
                    fastCalls++;
                    return width is { } w
                        ? fastWrapped.Measure(part, typeface, size, w, flowDirection: direction)
                        : MeasureSingleLine(part, typeface, size, 1.0, direction);
                });

            Assert.Equal(expected.FontSize, actual.FontSize, 6);
            Assert.Equal(expected.Width, actual.Width, 6);
            Assert.Equal(expected.Height, actual.Height, 6);
            Assert.Equal(expected.Left, actual.Left, 6);
            Assert.Equal(expected.Top, actual.Top, 6);
            Assert.True(fastCalls * 5 < linearCalls,
                $"Expected >80% reduction with real WPF measure: fast={fastCalls} vs linear={linearCalls}");
        });
    }

    // ── S5-02 UI-side: Parallel Plate synthesis & BuildDebugBoxes early-exit ─

    [Fact]
    public void DrawBubbles_ParallelPlatesProduceFrozenBrushesAndRenderCleanly()
    {
        OnSta(() =>
        {
            // Build a genuinely pictorial (non-flat, textured gradient) bitmap so CaptureBubbleBackdrop
            // produces real ImageBrush plates for every bubble, exercising Parallel.For across bubbles.
            using var picture = CreateTexturedPicture(520, 380);
            var backdrop = CaptureBubbleBackdrop.FromRepaired(picture);
            Assert.NotNull(backdrop);

            var tilt = new TiltedText(
                -8.0,
                false,
                new MediaPoint(360, 280),
                new Rect(280, 260, 160, 34),
                [
                    [
                        new MediaPoint(280, 260), new MediaPoint(440, 260),
                        new MediaPoint(440, 294), new MediaPoint(280, 294),
                    ],
                ]);

            var blocks = new List<TranslatedBlock>
            {
                new("First source line", "第一段翻譯測試文字", new Rect(24, 24, 180, 30), BackgroundColor: MediaColor.FromRgb(40, 60, 80)),
                new("Second source line", "第二段翻譯測試文字", new Rect(24, 90, 200, 34), BackgroundColor: MediaColor.FromRgb(60, 40, 80)),
                new("Third source line", "第三段翻譯測試文字，稍微長一點會自動折行", new Rect(24, 160, 170, 56),
                    [new Rect(24, 160, 170, 26), new Rect(24, 190, 170, 26)],
                    BackgroundColor: MediaColor.FromRgb(50, 70, 40)),
                new("Fourth source line", "第四段翻譯", new Rect(260, 40, 180, 32), BackgroundColor: MediaColor.FromRgb(80, 50, 40)),
                new("Tilted source", "傾斜卡片翻譯", new Rect(275, 250, 170, 54), RenderGlyphHeight: 26)
                {
                    BackgroundColor = MediaColor.FromRgb(30, 50, 70),
                    Tilt = tilt,
                },
            };

            var window = new OverlayWindow([], [], 0, 0, 520, 380, "EN", "ZH-HANT", false);
            try
            {
                var type = typeof(OverlayWindow);
                type.GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                var screen = (Rectangle)type.GetField("_physBounds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

                window.UpdateBlocks(blocks, [], screen.Left, screen.Top, 520, 380, "EN", "ZH-HANT", false, backdrop);

                var bgCanvas = (Canvas)window.FindName("BubbleBackgroundCanvas");
                var textCanvas = (Canvas)window.FindName("BubbleTextCanvas");
                Assert.Equal(blocks.Count, bgCanvas.Children.Count);
                Assert.Equal(blocks.Count, textCanvas.Children.Count);

                // Every bubble over the textured picture must have received a frozen ImageBrush plate.
                int plateCount = 0;
                foreach (Border bgBorder in bgCanvas.Children)
                {
                    if (bgBorder.Background is ImageBrush imgBrush)
                    {
                        Assert.True(imgBrush.IsFrozen, "Plate ImageBrush must be frozen for safe cross-thread mounting");
                        Assert.True(imgBrush.ImageSource.IsFrozen, "Plate BitmapSource must be frozen");
                        plateCount++;
                    }
                }
                Assert.Equal(blocks.Count, plateCount);

                // Ensure WPF renders the cross-thread frozen plates cleanly during screenshot export.
                bgCanvas.Measure(new WpfSize(520, 380));
                bgCanvas.Arrange(new Rect(0, 0, 520, 380));
                textCanvas.Measure(new WpfSize(520, 380));
                textCanvas.Arrange(new Rect(0, 0, 520, 380));
                var exported = window.RenderOverlayForSelection(screen.Left, screen.Top, 520, 380);
                Assert.NotNull(exported);
                Assert.Equal(520, exported.PixelWidth);
                Assert.Equal(380, exported.PixelHeight);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DrawBubbles_VerticalAndAcrossInColumnsParallelPlatesProduceFrozenBrushes()
    {
        OnSta(() =>
        {
            using var picture = CreateTexturedPicture(520, 420);
            var backdrop = CaptureBubbleBackdrop.FromRepaired(picture);
            Assert.NotNull(backdrop);

            var blocks = new List<TranslatedBlock>
            {
                new("縦書き一", "直排翻譯一", new Rect(40, 24, 34, 180), RenderGlyphHeight: 26, BackgroundColor: MediaColor.FromRgb(40, 60, 80)),
                new("縦書き二", "直排翻譯二", new Rect(110, 24, 34, 180), RenderGlyphHeight: 26, BackgroundColor: MediaColor.FromRgb(50, 70, 50)),
                new("横書き", "Across caption", new Rect(200, 40, 160, 32), BackgroundColor: MediaColor.FromRgb(70, 40, 60)) { RunsAcross = true },
                new("縦書き英", "A column set across over a textured scene", new Rect(220, 110, 40, 200), RenderGlyphHeight: 24,
                    BackgroundColor: MediaColor.FromRgb(45, 55, 75), LayoutIntent: OverlayLayoutIntent.AcrossInColumns),
            };

            var window = new OverlayWindow([], [], 0, 0, 520, 420, "JA", "ZH-HANT", true);
            try
            {
                var type = typeof(OverlayWindow);
                type.GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                var screen = (Rectangle)type.GetField("_physBounds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

                window.UpdateBlocks(blocks, [], screen.Left, screen.Top, 520, 420, "JA", "ZH-HANT", true, backdrop);

                var bgCanvas = (Canvas)window.FindName("BubbleBackgroundCanvas");
                Assert.Equal(blocks.Count, bgCanvas.Children.Count);
                Assert.All(bgCanvas.Children.Cast<Border>(), border =>
                {
                    var imgBrush = Assert.IsType<ImageBrush>(border.Background);
                    Assert.True(imgBrush.IsFrozen);
                    Assert.True(imgBrush.ImageSource.IsFrozen);
                });
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void BuildDebugBoxes_EarlyExitsWhenDebugFlagsAreDisabledAndDrawsWhenEnabled()
    {
        OnSta(() =>
        {
            var debug = SettingsService.Instance.Current.OcrDebug;
            var (oldGroups, oldLines, oldScope) = (debug.ShowGroupBoxes, debug.ShowLineBoxes, debug.ShowOnTranslation);
            debug.ShowGroupBoxes = false;
            debug.ShowLineBoxes = false;
            debug.ShowOnTranslation = true;

            var ocrBlocks = new List<OcrTextBlock>
            {
                new("Sample OCR", new Rect(10, 10, 120, 24), [new Rect(10, 10, 120, 24)]),
            };
            var window = new OverlayWindow([], [], 0, 0, 300, 200, "EN", "ZH-HANT", false);
            try
            {
                typeof(OverlayWindow).GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                var debugCanvas = (Canvas)window.FindName("DebugCanvas");

                window.ShowOcrDebug(ocrBlocks, 0, 0);
                Assert.Empty(debugCanvas.Children);

                debug.ShowGroupBoxes = true;
                window.ShowOcrDebug(ocrBlocks, 0, 0);
                Assert.Single(debugCanvas.Children.Cast<UIElement>());

                debug.ShowGroupBoxes = false;
                window.ShowOcrDebug(ocrBlocks, 0, 0);
                Assert.Empty(debugCanvas.Children);
            }
            finally
            {
                window.Close();
                (debug.ShowGroupBoxes, debug.ShowLineBoxes, debug.ShowOnTranslation) = (oldGroups, oldLines, oldScope);
            }
        });
    }

    // ── S6-05: IndicatorCanvas hosting & explicit spinner animation control ──

    [Fact]
    public void OverlayWindowXaml_DoesNotRunForeverLoadedStoryboardOnProcessingSpinner()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(Path.Combine(StringsParityTests.ProjectDirectory(), "Views", "Overlay", "OverlayWindow.xaml"));
        var spinner = doc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "ProcessingSpinner");

        Assert.DoesNotContain(spinner.Descendants(), e => e.Name.LocalName is "EventTrigger" or "BeginStoryboard" or "Storyboard");
        Assert.Contains(spinner.Descendants(), e => (string?)e.Attribute(x + "Name") == "ProcessingSpinnerRotate");

        var captureDoc = XDocument.Load(Path.Combine(StringsParityTests.ProjectDirectory(), "Views", "Capture", "ScreenCaptureWindow.xaml"));
        var host = captureDoc.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "OverlayContentHost");
        Assert.Equal("False", (string?)host.Attribute("IsHitTestVisible"));
    }

    [Fact]
    public void IndicatorCanvas_IsHostedInCaptureHostAndStopsSpinnerWhenHidden()
    {
        OnSta(() =>
        {
            var captureHost = new Canvas { IsHitTestVisible = false };
            var overlayWindow = new OverlayWindow([], [], 0, 0, 300, 200, "EN", "ZH-HANT", false);
            try
            {
                var overlayType = typeof(OverlayWindow);
                overlayType.GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(overlayWindow, true);
                var screen = (Rectangle)overlayType.GetField("_physBounds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(overlayWindow)!;

                var indicatorCanvas = (Canvas)overlayWindow.FindName("IndicatorCanvas");
                var processingBorder = (Border)overlayWindow.FindName("ProcessingBorder");
                var spinnerRotate = (RotateTransform)overlayWindow.FindName("ProcessingSpinnerRotate");
                var layerRoot = (Grid)overlayWindow.FindName("LayerRoot");

                // Before ShowProcessing: no animation is running on TimeManager.
                Assert.Equal(Visibility.Collapsed, processingBorder.Visibility);
                Assert.False(spinnerRotate.HasAnimatedProperties);

                // IndicatorCanvas is included as the topmost CaptureHostedLayer.
                var hostedLayers = overlayWindow.CaptureHostedLayers;
                Assert.Same(indicatorCanvas, hostedLayers[^1]);

                // Host on opaque capture host via ScreenCaptureWindow.MountOverlayContent:
                // IndicatorCanvas leaves OverlayWindow's LayerRoot.
                ScreenCaptureWindow.MountOverlayContent(captureHost, hostedLayers);
                Assert.Same(captureHost, indicatorCanvas.Parent);
                Assert.DoesNotContain(indicatorCanvas, layerRoot.Children.Cast<UIElement>());

                // Calling MountOverlayContent again with the same layers is an idempotent no-op.
                ScreenCaptureWindow.MountOverlayContent(captureHost, overlayWindow.CaptureHostedLayers);
                Assert.Same(captureHost, indicatorCanvas.Parent);

                // ShowProcessing starts the rotation animation explicitly.
                overlayWindow.ShowProcessing(screen.Left + 10, screen.Top + 10, 120, 80, "Translating...");
                Assert.Equal(Visibility.Visible, processingBorder.Visibility);
                Assert.True(spinnerRotate.HasAnimatedProperties);

                // Calling ShowProcessing again keeps animation running cleanly.
                overlayWindow.ShowProcessing(screen.Left + 10, screen.Top + 10, 120, 80, "Translating...");
                Assert.True(spinnerRotate.HasAnimatedProperties);

                // UpdateBlocks hides the indicator and stops the animation clock (0 ticks when hidden).
                var sampleBlock = new TranslatedBlock("Hello", "你好", new Rect(20, 20, 80, 24));
                overlayWindow.UpdateBlocks([sampleBlock], [], screen.Left, screen.Top, 300, 200, "EN", "ZH-HANT", false);
                Assert.Equal(Visibility.Collapsed, processingBorder.Visibility);
                Assert.False(spinnerRotate.HasAnimatedProperties);

                // RenderOverlayForSelection still renders hosted bubbles cleanly and excludes IndicatorCanvas.
                var bgCanvas = (Canvas)overlayWindow.FindName("BubbleBackgroundCanvas");
                var textCanvas = (Canvas)overlayWindow.FindName("BubbleTextCanvas");
                bgCanvas.Measure(new WpfSize(300, 200));
                bgCanvas.Arrange(new Rect(0, 0, 300, 200));
                textCanvas.Measure(new WpfSize(300, 200));
                textCanvas.Arrange(new Rect(0, 0, 300, 200));
                var exported = overlayWindow.RenderOverlayForSelection(screen.Left, screen.Top, 300, 200);
                Assert.NotNull(exported);

                // RestoreIdle also stops the spinner when hiding from a processing state.
                overlayWindow.ShowProcessing(screen.Left + 10, screen.Top + 10, 120, 80, "Recognising...");
                Assert.True(spinnerRotate.HasAnimatedProperties);
                overlayWindow.RestoreIdle(hasVisibleBlocks: false);
                Assert.Equal(Visibility.Collapsed, processingBorder.Visibility);
                Assert.False(spinnerRotate.HasAnimatedProperties);

                // Detach from capture host and reattach locally for standalone mode.
                ScreenCaptureWindow.MountOverlayContent(captureHost, []);
                Assert.Empty(captureHost.Children);
                overlayWindow.ReattachHostedLayers();
                Assert.Same(layerRoot, indicatorCanvas.Parent);
                Assert.Same(indicatorCanvas, layerRoot.Children[^1]);
                Assert.Equal(7, layerRoot.Children.Count);

                // Re-hosting back onto capture host works cleanly too.
                ScreenCaptureWindow.MountOverlayContent(captureHost, overlayWindow.CaptureHostedLayers);
                Assert.Same(captureHost, indicatorCanvas.Parent);

                // Closing OverlayWindow while processing is active stops the spinner immediately.
                overlayWindow.ShowProcessing(screen.Left + 10, screen.Top + 10, 120, 80, "Still working...");
                Assert.True(spinnerRotate.HasAnimatedProperties);
                overlayWindow.Close();
                Assert.False(spinnerRotate.HasAnimatedProperties);
            }
            finally
            {
                if (overlayWindow.IsLoaded) overlayWindow.Close();
            }
        });
    }

    // ── Reference implementations & helpers ──────────────────────────────────

    private static double ReferenceLinearGroupedFontSize(
        string text,
        Typeface typeface,
        double preferredFontSize,
        double minimumFontSize,
        double maxTextWidth,
        int maxLineCount,
        double maxBorderHeight,
        FlowDirection direction,
        WrappedTextMeasure measure,
        ref int calls)
    {
        int EstimateLines(double size, ref int count)
        {
            count++;
            var singleLine = MeasureSingleLine(text, typeface, size, 1.0, direction);
            if (singleLine.Width <= maxTextWidth) return 1;

            count++;
            var wrapped = measure.Measure(text, typeface, size, maxTextWidth, flowDirection: direction);
            count++;
            var lineHeight = Math.Max(1, MeasureSingleLine("Ag", typeface, size, 1.0).Height);
            return Math.Max(1, (int)Math.Ceiling((wrapped.Height - 0.1) / lineHeight));
        }

        for (double size = preferredFontSize; size >= minimumFontSize; size -= 0.5)
        {
            calls++;
            var wrapped = measure.Measure(text, typeface, size, maxTextWidth, flowDirection: direction);
            var borderHeight = wrapped.Height + BubbleVerticalPadding;
            if (EstimateLines(size, ref calls) <= maxLineCount && borderHeight <= maxBorderHeight)
                return size;
        }

        for (double size = minimumFontSize - 0.5; size >= GroupedEmergencyMinFontSize; size -= 0.5)
        {
            calls++;
            var wrapped = measure.Measure(text, typeface, size, maxTextWidth, flowDirection: direction);
            var borderHeight = wrapped.Height + BubbleVerticalPadding;
            if (EstimateLines(size, ref calls) <= maxLineCount && borderHeight <= maxBorderHeight)
                return size;
        }

        return GroupedEmergencyMinFontSize;
    }

    private static AcrossInColumnsFit ReferenceLinearAcrossFit(
        string text,
        double sourceWidth,
        double sourceHeight,
        double preferredFontSize,
        double readableFontSize,
        double emergencyFontSize,
        AcrossInColumnsRoom room,
        Func<string, double, double?, WpfSize> measure,
        bool keepSize = false)
    {
        const double sizeStep = 0.5;
        static double AtLeast(double floor, double value) => double.IsFinite(value) ? Math.Max(floor, value) : floor;

        sourceWidth = AtLeast(1, sourceWidth);
        sourceHeight = AtLeast(1, sourceHeight);
        emergencyFontSize = AtLeast(1, emergencyFontSize);
        readableFontSize = AtLeast(emergencyFontSize, readableFontSize);
        preferredFontSize = AtLeast(readableFontSize, preferredFontSize);
        room = new(AtLeast(0, room.Left), AtLeast(0, room.Right), AtLeast(0, room.Below));

        double widest = sourceWidth + room.Left + room.Right;
        double comfortable = keepSize ? widest : Math.Min(widest, sourceWidth + preferredFontSize * 2);
        double tallest = sourceHeight + room.Below;
        double groupHeight = keepSize ? tallest : sourceHeight;
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        double LongestWord(double size)
        {
            double longest = 0;
            foreach (var word in words)
                longest = Math.Max(longest, measure(word, size, null).Width);
            return Math.Ceiling(longest) + 1;
        }

        (double Size, double Width, double Height) Narrowest(
            double size, double low, double high, double highHeight, double maxHeight)
        {
            var atLow = measure(text, size, low);
            if (atLow.Height <= maxHeight) return (size, low, atLow.Height);
            while (high - low > 1)
            {
                double middle = (low + high) / 2;
                var atMiddle = measure(text, size, middle);
                if (atMiddle.Height <= maxHeight) { high = middle; highHeight = atMiddle.Height; }
                else { low = middle; }
            }
            return (size, high, highHeight);
        }

        (double Size, double Width, double Height)? Search(
            double from, double to, double maxWidth, double maxHeight, int maxPieces = 1)
        {
            for (double size = from; size >= to - 0.001; size -= sizeStep)
            {
                double narrowest = Math.Max(sourceWidth, LongestWord(size));
                if (narrowest > maxWidth)
                {
                    if (narrowest > maxWidth * maxPieces) continue;
                    narrowest = Math.Max(sourceWidth, maxWidth);
                }
                var atWidest = measure(text, size, maxWidth);
                if (atWidest.Height > maxHeight) continue;
                return Narrowest(size, narrowest, maxWidth, atWidest.Height, maxHeight);
            }
            return null;
        }

        var found =
            Search(preferredFontSize, readableFontSize, comfortable, groupHeight)
            ?? Search(preferredFontSize, readableFontSize, widest, groupHeight)
            ?? Search(preferredFontSize, readableFontSize, widest, tallest)
            ?? (words.All(word => word.Length <= AcrossInColumnsLayout.OrdinaryWordLength)
                ? Search(readableFontSize - sizeStep, emergencyFontSize, widest, tallest)
                : null)
            ?? Search(preferredFontSize, readableFontSize, widest, tallest, maxPieces: 2)
            ?? Search(preferredFontSize, readableFontSize, widest, tallest, maxPieces: int.MaxValue)
            ?? Search(readableFontSize - sizeStep, emergencyFontSize, widest, tallest, maxPieces: int.MaxValue);

        if (found is not { } fit)
        {
            double width = Math.Max(sourceWidth, Math.Min(widest, LongestWord(emergencyFontSize)));
            fit = (emergencyFontSize, width, measure(text, emergencyFontSize, width).Height);
        }

        double left = (sourceWidth - fit.Width) / 2;
        left = Math.Max(left, -room.Left);
        left = Math.Min(left, sourceWidth + room.Right - fit.Width);
        left = Math.Min(0, left);
        double top = fit.Height <= sourceHeight ? (sourceHeight - fit.Height) / 2 : 0;
        return new(fit.Size, left, top, fit.Width, fit.Height);
    }

    private static WpfSize Mono(string text, double size, double? width)
    {
        double advance = size * 0.55;
        double lineHeight = size * 1.3;
        if (width is not { } maxWidth) return new(text.Length * advance, lineHeight);

        int perLine = Math.Max(1, (int)Math.Floor(maxWidth / advance + 1e-9));
        int lines = 0;
        int used = 0;
        double widest = 0;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int need = used == 0 ? word.Length : used + 1 + word.Length;
            if (used > 0 && need <= perLine)
            {
                used = need;
            }
            else
            {
                if (used > 0) widest = Math.Max(widest, used * advance);
                int pieces = (word.Length + perLine - 1) / perLine;
                lines += pieces;
                used = word.Length - (pieces - 1) * perLine;
                if (pieces > 1) widest = Math.Max(widest, perLine * advance);
            }
        }
        widest = Math.Max(widest, used * advance);
        return new(widest, Math.Max(1, lines) * lineHeight);
    }

    private static WpfSize MeasureSingleLine(
        string text, Typeface typeface, double fontSize, double dpi,
        FlowDirection direction = FlowDirection.LeftToRight)
    {
        var formatted = new FormattedText(
            text, CultureInfo.CurrentCulture, direction, typeface, fontSize, MediaBrushes.Black, dpi);
        return new WpfSize(formatted.Width, formatted.Height);
    }

    private static Bitmap CreateTexturedPicture(int width, int height)
    {
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var data = bitmap.LockBits(
            new Rectangle(0, 0, width, height),
            System.Drawing.Imaging.ImageLockMode.WriteOnly,
            System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            var rowBytes = new byte[width * 3];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    // Smooth diagonal gradient plus deterministic high-frequency texture so
                    // Crispness < SharpNeighbourhood and Uniformity < SoftFlatShare everywhere.
                    int hash = ((x * 73856093) ^ (y * 19349663)) & 0xFF;
                    int r = Math.Clamp((x * 180 / width) + (hash % 47), 0, 255);
                    int g = Math.Clamp((y * 180 / height) + ((hash >> 2) % 47), 0, 255);
                    int b = Math.Clamp(((x + y) * 140 / (width + height)) + ((hash >> 4) % 47), 0, 255);
                    rowBytes[x * 3] = (byte)b;
                    rowBytes[x * 3 + 1] = (byte)g;
                    rowBytes[x * 3 + 2] = (byte)r;
                }
                Marshal.Copy(rowBytes, 0, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes.Length);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return bitmap;
    }

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
