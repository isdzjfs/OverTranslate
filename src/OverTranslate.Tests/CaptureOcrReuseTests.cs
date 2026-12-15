using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// A capture's recognition is handed back only when everything recognition is given is unchanged.
/// </summary>
public class CaptureOcrReuseTests
{
    private static readonly List<OcrTextBlock> Found = [new("HELLO", new Rect(0, 0, 10, 10))];

    private static readonly object Capture = new();
    private static readonly Rect Region = new(100, 200, 300, 40);

    private static CaptureOcrReuse Remembering(bool verticalText = false,
        CaptureLayoutMode layoutMode = CaptureLayoutMode.General)
    {
        var reuse = new CaptureOcrReuse();
        reuse.Remember(Capture, Region, "ja", verticalText, layoutMode, Found);
        return reuse;
    }

    [Fact]
    public void TheSameCropAskedTheSameWay_IsReused()
    {
        Assert.True(Remembering().TryGet(Capture, Region, "ja", false, CaptureLayoutMode.General, out var blocks));
        Assert.Same(Found, blocks);
    }

    /// <summary>
    /// 複製原文 hands the frame back and the next 翻譯 cuts it again: a new bitmap, the same pixels.
    /// </summary>
    [Fact]
    public void TheSameRegionCutAgain_IsReused()
    {
        var again = new Rect(Region.X, Region.Y, Region.Width, Region.Height);

        Assert.True(Remembering().TryGet(Capture, again, "ja", false, CaptureLayoutMode.General, out _));
    }

    /// <summary>The language is compared as recognition receives it.</summary>
    [Fact]
    public void TheSameLanguageWrittenDifferently_IsReused()
    {
        Assert.True(Remembering().TryGet(Capture, Region, " JA ", false, CaptureLayoutMode.General, out _));
    }

    [Fact]
    public void AnotherRegion_IsRecognisedAgain()
    {
        var moved = new Rect(Region.X + 1, Region.Y, Region.Width, Region.Height);

        Assert.False(Remembering().TryGet(Capture, moved, "ja", false, CaptureLayoutMode.General, out var blocks));
        Assert.Empty(blocks);
    }

    /// <summary>Another capture is another screenshot, whatever region of it is asked about.</summary>
    [Fact]
    public void AnotherCapture_IsRecognisedAgain()
    {
        Assert.False(Remembering().TryGet(new object(), Region, "ja", false, CaptureLayoutMode.General, out _));
    }

    [Fact]
    public void AnotherSourceLanguage_IsRecognisedAgain()
    {
        Assert.False(Remembering().TryGet(Capture, Region, "en", false, CaptureLayoutMode.General, out _));
    }

    [Fact]
    public void AnotherOrientation_IsRecognisedAgain()
    {
        Assert.False(Remembering().TryGet(Capture, Region, "ja", true, CaptureLayoutMode.General, out _));
    }

    [Fact]
    public void AnotherLayoutMode_IsRecognisedAgain()
    {
        Assert.False(Remembering().TryGet(Capture, Region, "ja", false, CaptureLayoutMode.Interface, out _));
    }

    /// <summary>Vertical recognition never looks at the mode, so changing it changes nothing.</summary>
    [Fact]
    public void AnotherLayoutMode_OnVerticalText_IsReused()
    {
        var reuse = Remembering(verticalText: true);

        Assert.True(reuse.TryGet(Capture, Region, "ja", true, CaptureLayoutMode.Interface, out _));
    }

    [Fact]
    public void AfterClear_NothingIsReused()
    {
        var reuse = Remembering();
        reuse.Clear();

        Assert.False(reuse.TryGet(Capture, Region, "ja", false, CaptureLayoutMode.General, out _));
    }

    /// <summary>Nothing found sends the box back to be redrawn; there is nothing worth keeping.</summary>
    [Fact]
    public void ARecognitionThatFoundNothing_IsNotKept()
    {
        var reuse = Remembering();
        reuse.Remember(Capture, Region, "ja", false, CaptureLayoutMode.General, []);

        Assert.False(reuse.TryGet(Capture, Region, "ja", false, CaptureLayoutMode.General, out _));
    }

    [Theory]
    [InlineData("ZH", "ZH-HANT")]
    [InlineData("zh-hant", " zh ")]
    [InlineData("FR", "DE")]
    [InlineData("FR", "ES")]
    [InlineData("DE", "IT")]
    [InlineData("ES", "PT")]
    [InlineData("IT", "FR")]
    [InlineData("RU", "UK")]
    [InlineData("uk", " ru ")]
    public void EquivalentOcrSourceLanguages_ReuseCachedBlocks(string rememberedLang, string queriedLang)
    {
        var reuse = new CaptureOcrReuse();
        reuse.Remember(Capture, Region, rememberedLang, false, CaptureLayoutMode.General, Found);

        Assert.True(reuse.TryGet(Capture, Region, queriedLang, false, CaptureLayoutMode.General, out var blocks));
        Assert.Same(Found, blocks);
    }

    [Theory]
    [InlineData("JA", "ZH")]
    [InlineData("JA", "ZH-HANT")]
    [InlineData("JA", "AUTO")]
    [InlineData("JA", "EN")]
    [InlineData("JA", "KO")]
    [InlineData("EN", "FR")]
    [InlineData("EN", "DE")]
    [InlineData("EN", "ES")]
    [InlineData("EN", "IT")]
    [InlineData("EN", "PT")]
    [InlineData("EN", "AUTO")]
    [InlineData("EN", "ZH")]
    [InlineData("EN", "RU")]
    [InlineData("EN", "KO")]
    [InlineData("AUTO", "ZH")]
    [InlineData("AUTO", "ZH-HANT")]
    [InlineData("AUTO", "FR")]
    [InlineData("AUTO", "RU")]
    [InlineData("AUTO", "KO")]
    [InlineData("KO", "ZH")]
    [InlineData("KO", "RU")]
    [InlineData("KO", "FR")]
    [InlineData("ZH", "RU")]
    [InlineData("ZH", "FR")]
    [InlineData("RU", "FR")]
    public void DistinctOcrSourceLanguages_DoNotShareCacheSlot(string rememberedLang, string queriedLang)
    {
        var reuse = new CaptureOcrReuse();
        reuse.Remember(Capture, Region, rememberedLang, false, CaptureLayoutMode.General, Found);

        Assert.False(reuse.TryGet(Capture, Region, queriedLang, false, CaptureLayoutMode.General, out var blocks));
        Assert.Empty(blocks);
    }

    [Fact]
    public void MultiSlotWithinSameCapture_RemembersOrientationLayoutAndLanguageSwitches()
    {
        var reuse = new CaptureOcrReuse();
        var horizontalJa = new List<OcrTextBlock> { new("H-JA", new Rect(0, 0, 10, 10)) };
        var verticalJa = new List<OcrTextBlock> { new("V-JA", new Rect(0, 0, 10, 10)) };
        var interfaceJa = new List<OcrTextBlock> { new("I-JA", new Rect(0, 0, 10, 10)) };
        var horizontalEn = new List<OcrTextBlock> { new("H-EN", new Rect(0, 0, 10, 10)) };

        reuse.Remember(Capture, Region, "JA", false, CaptureLayoutMode.General, horizontalJa);
        reuse.Remember(Capture, Region, "JA", true, CaptureLayoutMode.General, verticalJa);
        reuse.Remember(Capture, Region, "JA", false, CaptureLayoutMode.Interface, interfaceJa);
        reuse.Remember(Capture, Region, "EN", false, CaptureLayoutMode.General, horizontalEn);

        Assert.True(reuse.TryGet(Capture, Region, "JA", false, CaptureLayoutMode.General, out var hit1));
        Assert.Same(horizontalJa, hit1);
        Assert.True(reuse.TryGet(Capture, Region, "JA", true, CaptureLayoutMode.Interface, out var hit2));
        Assert.Same(verticalJa, hit2);
        Assert.True(reuse.TryGet(Capture, Region, "JA", false, CaptureLayoutMode.Interface, out var hit3));
        Assert.Same(interfaceJa, hit3);
        Assert.True(reuse.TryGet(Capture, Region, "EN", false, CaptureLayoutMode.General, out var hit4));
        Assert.Same(horizontalEn, hit4);
    }

    [Fact]
    public void MultiSlotCache_EvictsLeastRecentlyUsedPastCapacityAndClearsOnNewCapture()
    {
        var reuse = new CaptureOcrReuse();
        var regions = Enumerable.Range(0, CaptureOcrReuse.MaxEntries + 1)
            .Select(i => new Rect(i * 10, 0, 100, 30))
            .ToArray();
        var payloads = Enumerable.Range(0, regions.Length)
            .Select(i => new List<OcrTextBlock> { new($"R{i}", regions[i]) })
            .ToArray();

        for (var i = 0; i < CaptureOcrReuse.MaxEntries; i++)
            reuse.Remember(Capture, regions[i], "EN", false, CaptureLayoutMode.General, payloads[i]);

        // Refresh slot 0 so slot 1 becomes the least recently used entry.
        Assert.True(reuse.TryGet(Capture, regions[0], "EN", false, CaptureLayoutMode.General, out var refreshed));
        Assert.Same(payloads[0], refreshed);

        // Inserting one more slot must evict slot 1 while keeping slot 0 and slots 2..MaxEntries.
        reuse.Remember(Capture, regions[^1], "EN", false, CaptureLayoutMode.General, payloads[^1]);

        Assert.True(reuse.TryGet(Capture, regions[0], "EN", false, CaptureLayoutMode.General, out _));
        Assert.False(reuse.TryGet(Capture, regions[1], "EN", false, CaptureLayoutMode.General, out _));
        Assert.True(reuse.TryGet(Capture, regions[^1], "EN", false, CaptureLayoutMode.General, out var newest));
        Assert.Same(payloads[^1], newest);

        // Empty remember removes only the targeted slot and preserves sibling slots.
        reuse.Remember(Capture, regions[0], "EN", false, CaptureLayoutMode.General, []);
        Assert.False(reuse.TryGet(Capture, regions[0], "EN", false, CaptureLayoutMode.General, out _));
        Assert.True(reuse.TryGet(Capture, regions[^1], "EN", false, CaptureLayoutMode.General, out _));

        // Remembering under a different capture session clears all entries from the previous session.
        var nextCapture = new object();
        reuse.Remember(nextCapture, Region, "ZH", false, CaptureLayoutMode.General, Found);
        Assert.False(reuse.TryGet(Capture, regions[^1], "EN", false, CaptureLayoutMode.General, out _));
        Assert.True(reuse.TryGet(nextCapture, Region, "ZH-HANT", false, CaptureLayoutMode.General, out var nextHit));
        Assert.Same(Found, nextHit);
    }
}
