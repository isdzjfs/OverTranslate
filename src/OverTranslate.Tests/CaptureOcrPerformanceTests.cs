using System.Collections.Concurrent;
using System.Drawing;
using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using RapidOcrNet;
using SkiaSharp;
using Xunit;

namespace OverTranslate.Tests;

public class CaptureOcrPerformanceTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(6, 2)]
    [InlineData(8, 3)]
    [InlineData(12, 4)]
    [InlineData(16, 6)]
    [InlineData(24, 6)]
    [InlineData(64, 6)]
    public void ParallelLinesFor_ScalesWithCoreCountAndCapsMemoryArena(int cores, int expected)
    {
        Assert.Equal(expected, OcrThreadBudget.ParallelLinesFor(cores));
    }

    [Fact]
    public void RecognizePartImages_WhenNotParallel_UsesBatchDelegate()
    {
        using var a = new SKBitmap(20, 10);
        using var b = new SKBitmap(60, 10);
        var batchCalls = 0;
        var singleCalls = 0;

        var result = OnnxOcrEngine.RecognizePartImages(
            [a, b],
            _ => { singleCalls++; return new TextLine { Chars = ["single"] }; },
            parts => { batchCalls++; return parts.Select((_, i) => new TextLine { Chars = [$"batch-{i}"] }).ToArray(); },
            parallel: false,
            maxParallelism: 4);

        Assert.Equal(1, batchCalls);
        Assert.Equal(0, singleCalls);
        Assert.Equal(["batch-0", "batch-1"], result.Select(line => string.Concat(line.Chars!)));
    }

    [Fact]
    public void RecognizePartImages_WhenParallel_SchedulesWidestFirstAndPreservesOriginalOrder()
    {
        var widths = new[] { 30, 120, 10, 90, 60 };
        var bitmaps = widths.Select(w => new SKBitmap(w, 12)).ToArray();
        try
        {
            var visitedWidths = new List<int>();
            var batchCalls = 0;

            var sequentialOrder = OnnxOcrEngine.RecognizePartImages(
                bitmaps,
                bmp =>
                {
                    visitedWidths.Add(bmp.Width);
                    return new TextLine { Chars = [$"w={bmp.Width}"] };
                },
                _ => { batchCalls++; return []; },
                parallel: true,
                maxParallelism: 2);

            Assert.Equal(0, batchCalls);
            Assert.Equal(widths.Select(w => $"w={w}"), sequentialOrder.Select(line => string.Concat(line.Chars!)));

            // Verify concurrent multi-crop recognition maps every result back to its exact index.
            var inFlight = 0;
            var peakInFlight = 0;
            var seen = new ConcurrentBag<int>();
            using var gate = new CountdownEvent(2);
            var concurrent = OnnxOcrEngine.RecognizePartImages(
                bitmaps,
                bmp =>
                {
                    var current = Interlocked.Increment(ref inFlight);
                    int observed;
                    do { observed = Volatile.Read(ref peakInFlight); }
                    while (current > observed && Interlocked.CompareExchange(ref peakInFlight, current, observed) != observed);

                    seen.Add(bmp.Width);
                    if (gate.CurrentCount > 0)
                    {
                        try { gate.Signal(); } catch (InvalidOperationException) { }
                        gate.Wait(TimeSpan.FromSeconds(2));
                    }

                    Interlocked.Decrement(ref inFlight);
                    return new TextLine { Chars = [$"p={bmp.Width}"] };
                },
                _ => { batchCalls++; return []; },
                parallel: true,
                maxParallelism: 4);

            Assert.Equal(0, batchCalls);
            Assert.True(peakInFlight >= 2, $"Expected concurrent execution, observed peak={peakInFlight}");
            Assert.Equal(widths.Select(w => $"p={w}"), concurrent.Select(line => string.Concat(line.Chars!)));
            Assert.Equal(widths.Length, seen.Count);
        }
        finally
        {
            foreach (var bmp in bitmaps) bmp.Dispose();
        }
    }

    [Fact]
    public async Task PreloadForCaptureAsync_LoadsUnloadedModelAndDoesNotEvictKeepWarmOtherLanguage()
    {
        using var engine = new OnnxOcrEngine();
        Assert.False(engine.IsLoaded("AUTO"));

        await engine.PreloadForCaptureAsync("AUTO");
        Assert.True(engine.IsLoaded("AUTO"));

        // Already loaded: returns immediately and stays loaded.
        await engine.PreloadForCaptureAsync("EN");
        Assert.True(engine.IsLoaded("AUTO"));

        // Hold Korean warm (simulating a realtime session) and confirm speculative capture preload
        // for AUTO does not evict it.
        engine.SetKeepWarm(true);
        await engine.PreloadAsync("KO");
        Assert.True(engine.IsLoaded("KO"));

        await engine.PreloadForCaptureAsync("AUTO");
        Assert.True(engine.IsLoaded("KO"));
        Assert.False(engine.IsLoaded("AUTO"));
    }

    [Theory]
    [InlineData("ポップアップ", false)] // ア after プ cannot join -> Merge always returns null
    [InlineData("なやみ", false)]       // や after な cannot join -> Merge always returns null
    [InlineData("ラア", false)]         // ア after ラ cannot join -> Merge always returns null
    [InlineData("メロン", false)]       // no large small-kana twin
    [InlineData("Hello World", false)]  // pure Latin
    [InlineData("漢字のみ", false)]     // pure Kanji
    [InlineData("カメラ", true)]        // カ has small twin ヵ which joins unconditionally
    [InlineData("やって", true)]        // line-initial や can join (j == 0)
    [InlineData("きや", true)]          // や after き joins
    [InlineData("ディヴイ", true)]      // イ after ヴ joins
    [InlineData("つていうか", true)]    // つ joins anywhere
    [InlineData("はあ", true)]          // hiragana vowel あ joins anywhere
    [InlineData("一カ月", true)]        // カ joins anywhere
    public void SmallKanaReread_CanMergeAnySmallKana_MatchesMergePredecessorRules(string text, bool expected)
    {
        var chars = text.Select(c => c.ToString()).ToArray();
        Assert.Equal(expected, SmallKanaReread.CanMergeAnySmallKana(chars));

        if (!expected)
        {
            // Prove mathematical equivalence: even if a second reading flipped EVERY large twin to small,
            // Merge must still return null whenever CanMergeAnySmallKana is false.
            const string large = "つやゆよあいうえおわツヤユヨアイウエオワカケ";
            const string small = "っゃゅょぁぃぅぇぉゎッャュョァィゥェォヮヵヶ";
            var forcedSmall = chars.Select(c =>
            {
                var at = c.Length == 1 ? large.IndexOf(c[0]) : -1;
                return at >= 0 ? small[at].ToString() : c;
            }).ToArray();
            var scores = Enumerable.Repeat(0.9f, chars.Length).ToArray();
            Assert.Null(SmallKanaReread.Merge(chars, scores, forcedSmall, scores));
        }
    }

    [Fact]
    public void SmallKanaReread_Reread_SkipsLinesThatCannotMergeAndLiftsSubThresholdConfidence()
    {
        using var cropA = new SKBitmap(80, 20);
        using var cropB = new SKBitmap(80, 20);
        cropA.Erase(SKColors.White);
        cropB.Erase(SKColors.White);

        // Neither line can merge under Joins rules -> recognize delegate must NOT be called at all.
        var calls = 0;
        var skipped = SmallKanaReread.Reread(
            new TextRecognizer(),
            [cropA, cropB],
            [
                new TextLine { Chars = ["ポ", "ッ", "プ", "ア", "ッ", "プ"], CharScores = [0.9f, 0.9f, 0.9f, 0.9f, 0.9f, 0.9f] },
                new TextLine { Chars = ["な", "や", "み"], CharScores = [0.9f, 0.9f, 0.9f] },
            ],
            count: 2,
            recognize: _ => { calls++; return []; });

        Assert.Null(skipped);
        Assert.Equal(0, calls);

        // Guardrail #12: a reading with average confidence 0.58 (above TextScore 0.5, below
        // MinRecognitionConfidence 0.6) can be lifted to >= 0.60 by SmallKanaReread.Merge.
        var merged = SmallKanaReread.Merge(
            ["つ", "て"],
            [0.36f, 0.80f], // average = 0.58 < 0.60
            ["っ", "て"],
            [0.95f, 0.80f]);
        Assert.NotNull(merged);
        Assert.Equal("って", string.Concat(merged.Value.Chars));
        Assert.True(merged.Value.Scores.Average() >= 0.60f);
    }

    [Fact]
    public void SmallKanaReread_WithMargins_HistogramBackgroundMatchesMedianWithNoisyAndTransparentBorder()
    {
        using var part = new SKBitmap(new SKImageInfo(32, 12, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(part))
        {
            canvas.Clear(new SKColor(15, 25, 35, 255));
            // Sprinkle a few outlier border pixels (including semi-transparent) without exceeding median.
            using var paint = new SKPaint { Color = new SKColor(240, 220, 200, 128), BlendMode = SKBlendMode.Src };
            canvas.DrawRect(0, 0, 4, 1, paint);
            canvas.DrawRect(0, 11, 4, 1, paint);
        }

        using var padded = SmallKanaReread.WithMargins(part, 2);
        Assert.Equal(32, padded.Width);
        Assert.Equal(16, padded.Height);
        Assert.Equal(new SKColor(15, 25, 35, 255), padded.GetPixel(16, 0));
        Assert.Equal(new SKColor(15, 25, 35, 255), padded.GetPixel(16, 15));
    }

    [Fact]
    public void TextInkMetrics_EarlyExitsUnlessAtLeastTwoEligibleBlocksHaveDifferentScripts()
    {
        static OcrTextBlock Block(string text, Rect bounds, OcrLayoutScript script) =>
            new(text, bounds, LayoutScript: script, LayoutBounds: bounds);

        var wideLatin = Block("Wide Latin Line", new Rect(10, 10, 200, 20), OcrLayoutScript.Latin);
        var wideLatin2 = Block("Another Wide Latin", new Rect(10, 40, 220, 20), OcrLayoutScript.Latin);
        var narrowCjk = Block("短い", new Rect(10, 70, 60, 20), OcrLayoutScript.Cjk); // Width 60 < 20*8
        var shortCjk = Block("tiny", new Rect(10, 95, 100, 5), OcrLayoutScript.Cjk);  // Height 5 < 6
        var wideCjk = Block("十分に長い日本語の本文行です", new Rect(10, 110, 240, 20), OcrLayoutScript.Cjk);

        Assert.False(TextInkMetrics.NeedsInkMeasurement([]));
        Assert.False(TextInkMetrics.NeedsInkMeasurement([wideLatin]));
        Assert.False(TextInkMetrics.NeedsInkMeasurement([wideLatin, wideLatin2]));
        Assert.False(TextInkMetrics.NeedsInkMeasurement([wideLatin, narrowCjk, shortCjk]));
        Assert.True(TextInkMetrics.NeedsInkMeasurement([wideLatin, wideCjk]));
        Assert.True(TextInkMetrics.NeedsInkMeasurement([wideLatin, narrowCjk, wideCjk]));

        // Single-script Annotate skips pixel measurement altogether (LayoutInkHeight stays null).
        using var bmp = new Bitmap(300, 160);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            for (int x = 12; x < 200; x += 8)
                g.FillRectangle(System.Drawing.Brushes.Black, x, 14, 3, 12);
        }

        var singleScript = TextInkMetrics.Annotate(bmp, [wideLatin, wideLatin2]);
        Assert.All(singleScript, b => Assert.Null(b.LayoutInkHeight));

        // Cross-script Annotate runs full span-based measurement and matches Rgba8888 fallback.
        var crossScript = TextInkMetrics.Annotate(bmp, [wideLatin, wideCjk]);
        Assert.Equal(12, crossScript[0].LayoutInkHeight);
        Assert.Null(crossScript[1].LayoutInkHeight);

        using var bgra = OnnxOcrEngine.ConvertToSkBitmap(bmp);
        using var rgba = new SKBitmap(new SKImageInfo(bgra.Width, bgra.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        Assert.True(bgra.CopyTo(rgba, SKColorType.Rgba8888));
        Assert.Equal(
            TextInkMetrics.Measure(rgba, wideLatin.LayoutBounds),
            TextInkMetrics.Measure(bgra, wideLatin.LayoutBounds));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(17, 13)]
    [InlineData(128, 48)]
    [InlineData(333, 79)]
    public void ConvertToSkBitmap_UnsafeMemoryCopyPreservesEveryPixel(int width, int height)
    {
        using var gdi = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                gdi.SetPixel(x, y, Color.FromArgb(255, (x * 7 + y * 3) & 255, (x * 11 + y * 5) & 255, (x * 13 + y * 17) & 255));

        using var sk = OnnxOcrEngine.ConvertToSkBitmap(gdi);

        Assert.Equal(width, sk.Width);
        Assert.Equal(height, sk.Height);
        Assert.Equal(SKColorType.Bgra8888, sk.ColorType);
        Assert.Equal(SKAlphaType.Premul, sk.AlphaType);

        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var expected = gdi.GetPixel(x, y);
                var actual = sk.GetPixel(x, y);
                Assert.Equal(expected.R, actual.Red);
                Assert.Equal(expected.G, actual.Green);
                Assert.Equal(expected.B, actual.Blue);
                Assert.Equal(expected.A, actual.Alpha);
            }
    }
}
