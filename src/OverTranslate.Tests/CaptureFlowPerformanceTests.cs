using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using OverTranslate.Controls;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Ocr.Manga;
using OverTranslate.Views.Capture;
using Xunit;
using ComboBox = System.Windows.Controls.ComboBox;
using GdiColor = System.Drawing.Color;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;

namespace OverTranslate.Tests;

/// <summary>
/// Regression tests for Wave 2 capture-flow optimizations: manga hint short-circuiting,
/// <see cref="MangaModelStore"/> state caching &amp; invalidation across distinct temp directories,
/// <see cref="MangaModelHintText"/> render deduplication, <see cref="ToolbarWindow"/> width caching
/// and reposition gating, <see cref="BitmapInterop"/> opaque <c>Bgr32</c> parity,
/// <see cref="CaptureBackdropReuse"/> keying/invalidation, and fast-fail auxiliary cancellation in
/// <see cref="CaptureTranslationCoordinator"/>.
/// </summary>
public sealed class CaptureFlowPerformanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-flow-perf-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // ── S1-06: MangaModelOptions.HintFor short-circuiting ────────────────────

    [Theory]
    [InlineData(false, "AUTO", true, true)]
    [InlineData(false, "JA", true, true)]
    [InlineData(false, "EN", false, true)]
    [InlineData(true, "JA", true, false)]
    [InlineData(true, "AUTO", true, false)]
    public void MangaModelOptions_HintFor_ShortCircuitsWithoutTouchingStoreOrEngine(
        bool vertical, string sourceLanguage, bool followsCaptureSwitch, bool showModelHint)
    {
        int stateCalls = 0;
        int unavailableCalls = 0;
        int otherVersionCalls = 0;

        var hint = MangaModelOptions.HintFor(
            vertical,
            sourceLanguage,
            followsCaptureSwitch,
            showModelHint,
            () => { stateCalls++; return MangaModelState.Ready; },
            () => { unavailableCalls++; return MangaUnavailable.None; },
            () => { otherVersionCalls++; return true; });

        Assert.Equal(MangaModelHint.None, hint);
        Assert.Equal(0, stateCalls);
        Assert.Equal(0, unavailableCalls);
        Assert.Equal(0, otherVersionCalls);
    }

    [Fact]
    public void MangaModelOptions_HintFor_VerticalEvaluatesStateOnceAndDefersHasOtherVersion()
    {
        // Vertical + non-Japanese + NotDownloaded: State evaluated once, neither Unavailable nor HasOtherVersion called.
        int stateCalls = 0, unavailableCalls = 0, otherCalls = 0;
        var chooseJa = MangaModelOptions.HintFor(
            vertical: true,
            sourceLanguage: "AUTO",
            followsCaptureSwitch: true,
            showModelHint: true,
            () => { stateCalls++; return MangaModelState.NotDownloaded; },
            () => { unavailableCalls++; return MangaUnavailable.NotDownloaded; },
            () => { otherCalls++; return true; });

        Assert.Equal(MangaModelHint.ChooseJapanese, chooseJa);
        Assert.Equal(1, stateCalls);
        Assert.Equal(0, unavailableCalls);
        Assert.Equal(0, otherCalls);

        // Vertical + Japanese + Ready: State once, Unavailable once, HasOtherVersion never.
        stateCalls = unavailableCalls = otherCalls = 0;
        var applied = MangaModelOptions.HintFor(
            vertical: true,
            sourceLanguage: "JA",
            followsCaptureSwitch: true,
            showModelHint: true,
            () => { stateCalls++; return MangaModelState.Ready; },
            () => { unavailableCalls++; return MangaUnavailable.None; },
            () => { otherCalls++; return true; });

        Assert.Equal(MangaModelHint.Applied, applied);
        Assert.Equal(1, stateCalls);
        Assert.Equal(1, unavailableCalls);
        Assert.Equal(0, otherCalls);

        // Vertical + Japanese + NotDownloaded: State once, Unavailable never, HasOtherVersion once.
        stateCalls = unavailableCalls = otherCalls = 0;
        var outdated = MangaModelOptions.HintFor(
            vertical: true,
            sourceLanguage: "ja",
            followsCaptureSwitch: true,
            showModelHint: true,
            () => { stateCalls++; return MangaModelState.NotDownloaded; },
            () => { unavailableCalls++; return MangaUnavailable.NotDownloaded; },
            () => { otherCalls++; return true; });

        Assert.Equal(MangaModelHint.Outdated, outdated);
        Assert.Equal(1, stateCalls);
        Assert.Equal(0, unavailableCalls);
        Assert.Equal(1, otherCalls);
    }

    // ── S1-06: MangaModelStore caching & invalidation across temp dirs ───────

    private static readonly byte[] ModelBytes = Encoding.UTF8.GetBytes("manga-model-test-payload-0123456789");

    private static MangaModelManifest CreateManifest(string version = "1") => new(
        version,
        [new MangaModelSource("mock", "https://mock.example/{name}", null)],
        [new MangaModelFile(
            "detector",
            "detector.bin",
            ModelBytes.Length,
            Convert.ToHexString(SHA256.HashData(ModelBytes)).ToLowerInvariant())]);

    private sealed class OkServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(ModelBytes),
            });
    }

    [Fact]
    public async Task MangaModelStore_CachesDiskProbes_AndInvalidatesOnEveryMutationAndRelocate()
    {
        var dirA = Path.Combine(_root, "dir-a");
        var dirB = Path.Combine(_root, "dir-b");
        var manifestV1 = CreateManifest("1");

        var storeA = new MangaModelStore(manifestV1, dirA, new OkServer()) { RetryDelay = TimeSpan.Zero };
        var storeB = new MangaModelStore(manifestV1, dirB, new OkServer()) { RetryDelay = TimeSpan.Zero };

        // Repeated State & HasOtherVersion reads hit cache without extra disk probes.
        Assert.Equal(MangaModelState.NotDownloaded, storeA.State);
        int probesAfterFirstState = storeA.DiskProbeCount;
        Assert.Equal(1, probesAfterFirstState);
        Assert.Equal(MangaModelState.NotDownloaded, storeA.State);
        Assert.Equal(MangaModelState.NotDownloaded, storeA.State);
        Assert.Equal(probesAfterFirstState, storeA.DiskProbeCount);

        Assert.False(storeA.HasOtherVersion);
        int probesAfterFirstOther = storeA.DiskProbeCount;
        Assert.Equal(2, probesAfterFirstOther);
        Assert.False(storeA.HasOtherVersion);
        Assert.False(storeA.HasOtherVersion);
        Assert.Equal(probesAfterFirstOther, storeA.DiskProbeCount);

        // Prime storeB on a distinct temp dir: mutating storeA must NOT break or leak into storeB.
        Assert.Equal(MangaModelState.NotDownloaded, storeB.State);
        int storeBProbes = storeB.DiskProbeCount;

        // Download in dirA invalidates storeA (and any sibling store on dirA), leaves dirB untouched.
        var siblingA = new MangaModelStore(manifestV1, dirA, new OkServer()) { RetryDelay = TimeSpan.Zero };
        Assert.Equal(MangaModelState.NotDownloaded, siblingA.State);

        await storeA.DownloadAsync();
        Assert.Equal(MangaModelState.Ready, storeA.State);
        Assert.Equal(MangaModelState.Ready, siblingA.State);

        // storeB on distinct temp dir still hits its own cache with zero extra probes.
        Assert.Equal(MangaModelState.NotDownloaded, storeB.State);
        Assert.Equal(storeBProbes, storeB.DiskProbeCount);

        // Relocating storeB to dirA invalidates cache and immediately observes Ready.
        storeB.Relocate(dirA, null);
        Assert.Equal(MangaModelState.Ready, storeB.State);

        // Deleting via storeA invalidates both storeA and relocated storeB.
        storeA.Delete();
        Assert.Equal(MangaModelState.NotDownloaded, storeA.State);
        Assert.Equal(MangaModelState.NotDownloaded, storeB.State);

        // HasOtherVersion updates cleanly across download of v1 -> check v2 -> download v2.
        await storeA.DownloadAsync();
        var storeV2 = new MangaModelStore(CreateManifest("2"), dirA, new OkServer()) { RetryDelay = TimeSpan.Zero };
        Assert.True(storeV2.HasOtherVersion);
        int v2Probes = storeV2.DiskProbeCount;
        Assert.True(storeV2.HasOtherVersion);
        Assert.Equal(v2Probes, storeV2.DiskProbeCount);

        await storeV2.DownloadAsync();
        Assert.Equal(MangaModelState.Ready, storeV2.State);
        Assert.False(storeV2.HasOtherVersion);
    }

    // ── S1-06: MangaModelHintText render deduplication ───────────────────────

    [Fact]
    public void MangaModelHintText_SkipsRedundantRenderWhenInputsAreUnchanged() => OnSta(() =>
    {
        var hint = new MangaModelHintText
        {
            CollapsesWhenHidden = true,
            FollowsCaptureHintSwitch = true,
        };

        hint.Show(vertical: false, sourceLanguage: "AUTO");
        Assert.Equal(1, hint.RenderCount);
        Assert.Equal(MangaModelHint.None, hint.Hint);

        // Identical inputs (including what Loaded sees right after constructor Show) skip re-rendering.
        hint.Show(vertical: false, sourceLanguage: "AUTO");
        Assert.Equal(1, hint.RenderCount);

        // Raising Loaded with identical inputs must not trigger a duplicate Render.
        hint.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert.Equal(1, hint.RenderCount);

        // Changing inputs triggers a fresh Render.
        hint.Show(vertical: true, sourceLanguage: "EN");
        Assert.Equal(2, hint.RenderCount);

        hint.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
    });

    // ── S1-06: ToolbarWindow selector width cache & reposition gating ────────

    [Theory]
    [InlineData(1.0, 1.0, 1.0, 640, 48, false)]
    [InlineData(1.5, 1.5, 1.5, 640, 48, false)]
    [InlineData(1.0, 1.5, 1.5, 640, 48, true)]
    [InlineData(1.0, 1.0, 1.5, 640, 48, true)]
    [InlineData(1.0, 1.0, 1.0, 0, 48, true)]
    [InlineData(1.0, 1.0, 1.0, 640, 0, true)]
    public void ToolbarWindow_NeedsPostLoadReposition_SkipsOnlyUniformDpiWithSettledSize(
        double dpiBefore, double dpiAfter, double targetScale, double width, double height, bool expected) =>
        Assert.Equal(expected, ToolbarWindow.NeedsPostLoadReposition(dpiBefore, dpiAfter, targetScale, width, height));

    [Fact]
    public void ToolbarWindow_SelectorWidthCache_ReusesAcrossOpensAndInvalidatesOnDpiOrHiddenProviders() => OnSta(() =>
    {
        ToolbarWindow.ClearSelectorWidthCache();
        var srcBox = new ComboBox();
        var tgtBox = new ComboBox();
        var providerBox = new ComboBox();

        var allProviders = ProviderVisibility.MenuItems(new AppSettings(), TranslationProvider.Google);
        var fewerProviders = allProviders.Where(p => p.Provider != TranslationProvider.Yandex).ToList();

        int before = ToolbarWindow.SelectorWidthMeasureCount;
        var lang1 = ToolbarWindow.GetOrMeasureLanguageSelectorWidths("en", "en-US", 1.0, srcBox, tgtBox);
        var prov1 = ToolbarWindow.GetOrMeasureProviderSelectorWidth("en", "en-US", 1.0, providerBox, allProviders);
        int afterFirst = ToolbarWindow.SelectorWidthMeasureCount;
        Assert.Equal(before + 2, afterFirst);

        // Second lookup with identical key hits cache (0 new FormattedText measurements).
        var lang2 = ToolbarWindow.GetOrMeasureLanguageSelectorWidths("en", "en-US", 1.0, srcBox, tgtBox);
        var prov2 = ToolbarWindow.GetOrMeasureProviderSelectorWidth("en", "en-US", 1.0, providerBox, allProviders);
        Assert.Equal(lang1, lang2);
        Assert.Equal(prov1, prov2);
        Assert.Equal(afterFirst, ToolbarWindow.SelectorWidthMeasureCount);

        // Changing hidden-provider signature re-measures ONLY the provider box.
        _ = ToolbarWindow.GetOrMeasureProviderSelectorWidth("en", "en-US", 1.0, providerBox, fewerProviders);
        Assert.Equal(afterFirst + 1, ToolbarWindow.SelectorWidthMeasureCount);

        // Changing DPI triggers a cache miss and fresh measurement.
        _ = ToolbarWindow.GetOrMeasureLanguageSelectorWidths("en", "en-US", 1.5, srcBox, tgtBox);
        Assert.Equal(afterFirst + 2, ToolbarWindow.SelectorWidthMeasureCount);

        Assert.InRange(lang1.SrcWidth, 40, ToolbarWindow.MaxSelectorWidth);
        Assert.InRange(lang1.TgtWidth, 40, ToolbarWindow.MaxSelectorWidth);
        Assert.InRange(prov1, 40, ToolbarWindow.MaxSelectorWidth);
    });

    // ── S1-05: BitmapInterop opaque Bgr32 parity ─────────────────────────────

    [Theory]
    [InlineData(GdiPixelFormat.Format32bppArgb)]
    [InlineData(GdiPixelFormat.Format32bppRgb)]
    [InlineData(GdiPixelFormat.Format24bppRgb)]
    public void BitmapInterop_ToBitmapSource_OpaqueProducesFrozenBgr32WithIdenticalRgbPixels(GdiPixelFormat format)
    {
        const int width = 37;
        const int height = 23;
        using var bitmap = new Bitmap(width, height, format);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                bitmap.SetPixel(x, y, GdiColor.FromArgb(255, (x * 7) & 0xFF, (y * 11) & 0xFF, ((x + y) * 5) & 0xFF));

        var bgra = BitmapInterop.ToBitmapSource(bitmap, dpi: 144, opaque: false);
        var bgr = BitmapInterop.ToBitmapSource(bitmap, dpi: 144, opaque: true);

        Assert.True(bgr.IsFrozen);
        Assert.Equal(PixelFormats.Bgra32, bgra.Format);
        Assert.Equal(PixelFormats.Bgr32, bgr.Format);
        Assert.Equal(width, bgr.PixelWidth);
        Assert.Equal(height, bgr.PixelHeight);
        Assert.Equal(144, bgr.DpiX);
        Assert.Equal(144, bgr.DpiY);

        int stride = width * 4;
        var bgraPixels = new byte[stride * height];
        var bgrPixels = new byte[stride * height];
        bgra.CopyPixels(bgraPixels, stride, 0);
        bgr.CopyPixels(bgrPixels, stride, 0);

        for (int i = 0; i < bgraPixels.Length; i += 4)
        {
            Assert.Equal(bgraPixels[i], bgrPixels[i]);         // B
            Assert.Equal(bgraPixels[i + 1], bgrPixels[i + 1]); // G
            Assert.Equal(bgraPixels[i + 2], bgrPixels[i + 2]); // R
        }
    }

    // ── S5-04: CaptureBackdropReuse key & invalidation ───────────────────────

    [Fact]
    public void CaptureBackdropReuse_MatchesOcrReuseSemanticsAndClearsCleanly()
    {
        using var bmp = new Bitmap(32, 24, GdiPixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(GdiColor.White);
        var backdrop = CaptureBubbleBackdrop.FromRepaired(bmp)!;
        Assert.NotNull(backdrop);

        var reuse = new CaptureBackdropReuse();
        var window = new object();
        var region = new Rect(100, 200, 320, 240);

        reuse.Remember(window, region, "ja", verticalText: false, CaptureLayoutMode.General, backdrop);

        // Same key (case-normalized language, independent of target lang / provider) -> HIT!
        Assert.True(reuse.TryGet(window, region, "JA", verticalText: false, CaptureLayoutMode.General, out var hit));
        Assert.Same(backdrop, hit);

        // Horizontal distinguishes LayoutMode.
        Assert.False(reuse.TryGet(window, region, "JA", verticalText: false, CaptureLayoutMode.Interface, out _));

        // Different window, region, language, or orientation -> MISS!
        Assert.False(reuse.TryGet(new object(), region, "JA", verticalText: false, CaptureLayoutMode.General, out _));
        Assert.False(reuse.TryGet(window, new Rect(101, 200, 320, 240), "JA", verticalText: false, CaptureLayoutMode.General, out _));
        Assert.False(reuse.TryGet(window, region, "EN", verticalText: false, CaptureLayoutMode.General, out _));
        Assert.False(reuse.TryGet(window, region, "JA", verticalText: true, CaptureLayoutMode.General, out _));

        // Vertical ignores LayoutMode (same as CaptureOcrReuse).
        reuse.Remember(window, region, "JA", verticalText: true, CaptureLayoutMode.General, backdrop);
        Assert.True(reuse.TryGet(window, region, "ja", verticalText: true, CaptureLayoutMode.Interface, out var vertHit));
        Assert.Same(backdrop, vertHit);

        // Remember(null) clears cache; Clear() clears cache.
        reuse.Remember(window, region, "JA", verticalText: true, CaptureLayoutMode.General, null);
        Assert.False(reuse.TryGet(window, region, "JA", verticalText: true, CaptureLayoutMode.General, out _));

        reuse.Remember(window, region, "JA", verticalText: false, CaptureLayoutMode.General, backdrop);
        reuse.Clear();
        Assert.False(reuse.TryGet(window, region, "JA", verticalText: false, CaptureLayoutMode.General, out _));
    }

    // ── S1-08: Fast-fail cancels auxiliary backdrop & colour work immediately ─

    [Fact]
    public async Task CaptureTranslationCoordinator_FastFail_CancelsAuxTasksImmediatelyWithoutWaiting()
    {
        var auxCts = new CancellationTokenSource();
        var auxCancelledSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var slowColorTask = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), auxCts.Token);
            return "colors";
        });
        var slowBackdropTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), auxCts.Token);
                return "backdrop";
            }
            catch (OperationCanceledException)
            {
                auxCancelledSignal.TrySetResult(true);
                throw;
            }
        });
        var fastFailTranslation = Task.Run<string>(async () =>
        {
            await Task.Delay(15);
            throw new InvalidOperationException("provider fast failure");
        });

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CaptureTranslationCoordinator.AwaitWithFastFailAsync(
                fastFailTranslation, slowColorTask, slowBackdropTask, auxCts));
        sw.Stop();

        Assert.Equal("provider fast failure", ex.Message);
        // Must surface immediately rather than waiting seconds for backdrop/colour work.
        Assert.InRange(sw.ElapsedMilliseconds, 0, 1500);
        Assert.True(await auxCancelledSignal.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task CaptureTranslationCoordinator_HappyPath_ReturnsAllThreeConcurrentResults()
    {
        var auxCts = new CancellationTokenSource();
        var snapshotTask = Task.Run(() => "pixels", auxCts.Token);
        var translationTask = Task.Run(async () => { await Task.Delay(20); return "translated"; });
        var colorTask = Task.Run(async () => { _ = await snapshotTask; await Task.Delay(15); return "colors"; }, auxCts.Token);
        var backdropTask = Task.Run(async () => { _ = await snapshotTask; await Task.Delay(25); return "backdrop"; }, auxCts.Token);

        var result = await CaptureTranslationCoordinator.AwaitWithFastFailAsync(
            translationTask, colorTask, backdropTask, auxCts, snapshotTask);

        Assert.Equal("translated", result.Translation);
        Assert.Equal("colors", result.Colors);
        Assert.Equal("backdrop", result.Backdrop);
    }

    private static void OnSta(Action work)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { work(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
