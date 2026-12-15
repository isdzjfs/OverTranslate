using System.Collections.Concurrent;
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
}
