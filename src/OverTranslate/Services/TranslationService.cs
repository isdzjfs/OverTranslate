using System.Net.Http;
using NLog;
using OverTranslate.Translation;
using OverTranslate.Translation.Bing;
using OverTranslate.Translation.Google;
using OverTranslate.Translation.Lookup;
using OverTranslate.Translation.Microsoft;
using OverTranslate.Translation.Tencent;
using OverTranslate.Translation.Yandex;
using OverTranslate.Translation.Youdao;
using OverTranslate.Layout;
using OverTranslate.Models;
using OverTranslate.Services.Providers;

namespace OverTranslate.Services;

public record TranslatedBlock(
    string OriginalText,
    string TranslatedText,
    System.Windows.Rect Bounds,
    IReadOnlyList<System.Windows.Rect>? SourceLineBounds = null,
    double? RenderGlyphHeight = null,
    System.Windows.Media.Color BackgroundColor = default,
    System.Windows.Media.Color TextColor = default,

    // Set by placement, read by the overlay. Default until something decides otherwise, so the
    // realtime path and the translation providers carry it without knowing it is there.
    OverlayLayoutIntent LayoutIntent = OverlayLayoutIntent.Default)
{
    /// <summary>
    /// Carried over from the block this was read from — see <see cref="OcrTextBlock.RunsAcross"/>.
    /// </summary>
    /// <remarks>
    /// A property rather than a constructor parameter because every provider builds this record
    /// from the same five fields and none of them has any business deciding this one. They copy it
    /// across unread, which is all a translator can honestly do with it.
    /// </remarks>
    public bool RunsAcross { get; init; }

    /// <summary>
    /// Carried over from the block this was read from — see <see cref="OcrTextBlock.ReadAs"/>.
    /// </summary>
    public Realtime.RealtimeBlockMode? ReadAs { get; init; }

    /// <summary>
    /// Carried over from the block this was read from — see <see cref="OcrTextBlock.FontGlyphHeight"/>.
    /// </summary>
    public double? FontGlyphHeight { get; init; }

    /// <summary>
    /// Carried over from the block this was read from — see <see cref="OcrTextBlock.Tilt"/>.
    /// </summary>
    internal Ocr.TiltedText? Tilt { get; init; }

    /// <summary>
    /// True when no engine produced a translation and <see cref="TranslatedText"/> is only the
    /// original text standing in for one.
    /// </summary>
    /// <remarks>
    /// Said outright rather than left to be inferred from the two texts being equal: a number, a
    /// name or "OK" translates to itself, and a caller that retried those would retry forever.
    /// </remarks>
    public bool Untranslated { get; init; }

    /// <summary>
    /// True when the overlay leaves this line out: what it would draw is what the screen already
    /// shows. Set by realtime translation, and by capture translation with 過濾數字與縮寫 on — see
    /// Realtime.RealtimeHiddenText and CaptureFilteredTranslation.
    /// </summary>
    /// <remarks>
    /// Carried on the line rather than the line left out of the list, because everything but the
    /// drawing still needs it: the line holds its place among the others, its type size counts
    /// towards theirs, and a translation beside it keeps to its own room rather than growing over it.
    /// </remarks>
    public bool Hidden { get; init; }
}

public class TranslationService
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    // One client for every free engine, so a hung endpoint fails fast instead of stalling the batch.
    // Built by the engines library because how it speaks matters: see EngineHttp for why HTTP/2.
    private static readonly HttpClient Http = EngineHttp.CreateClient(TranslationTiming.Request);

    // DeepL's own, because it is an official API spoken to with the user's key and has no reason to
    // introduce itself as a browser. Its clock is everyone's: see TranslationTiming.
    private static readonly HttpClient DeepLHttp = new() { Timeout = TranslationTiming.Request };

    private readonly EngineProvider _google;
    private readonly EngineProvider _googleChrome;
    private readonly EngineProvider _bing;
    private readonly EngineProvider _microsoft;
    private readonly EngineProvider _youdao;
    private readonly EngineProvider _tranSmart;
    private readonly EngineProvider _yandex;
    private readonly DeepLProvider _deepL;
    private readonly OpenAiCompatibleProvider _openAi;
    private readonly LocalAiProvider _localAi;

    // Only when asked for, one word at a time; the names are what the dictionary card credits.
    private readonly DictionaryLookupProvider _googleDictionary;
    private readonly DictionaryLookupProvider _bingDictionary;
    private readonly DictionaryLookupProvider _microsoftDictionary;
    private readonly DictionaryLookupProvider _youdaoDictionary;

    private readonly GoogleConnectionKeepAlive _googleConnectionKeepAlive;

    public TranslationService() : this(http: null) { }

    internal TranslationService(
        HttpClient? http,
        Func<string>? loadGoogleKey = null,
        Action<string>? saveGoogleKey = null,
        Func<string>? loadTranSmartHost = null,
        Action<string>? saveTranSmartHost = null,
        Func<OpenAiCompatibleOptions>? openAiOptions = null,
        LocalAi.ILocalAiBackend? localAiBackend = null,
        Func<LocalAiOptions>? localAiOptions = null)
    {
        var client = http ?? Http;
        _googleConnectionKeepAlive = new(client, () => GoogleConnectionKeepAlive.IsWarmable(SettingsService.Instance.Current));

        _google = new EngineProvider(new GoogleWebTranslator(client));
        _googleChrome = new EngineProvider(new GoogleChromeTranslator(client,
            loadKey: loadGoogleKey ?? (() => SettingsService.Instance.Current.GoogleChromeApiKey),
            saveKey: saveGoogleKey ?? (key =>
            {
                SettingsService.Instance.Current.GoogleChromeApiKey = key;
                SettingsService.Instance.Save();
            })));
        _bing = new EngineProvider(new BingTranslator(client));
        _microsoft = new EngineProvider(new MicrosoftTranslator(client));
        _youdao = new EngineProvider(new YoudaoTranslator(client));
        _tranSmart = new EngineProvider(new TranSmartTranslator(client,
            loadHost: loadTranSmartHost ?? (() => SettingsService.Instance.Current.TranSmartHost),
            saveHost: saveTranSmartHost ?? (host =>
            {
                SettingsService.Instance.Current.TranSmartHost = host;
                SettingsService.Instance.Save();
            })));
        _yandex = new EngineProvider(new YandexTranslator(client));
        _deepL = new DeepLProvider(http ?? DeepLHttp);
        _openAi = new OpenAiCompatibleProvider(http, openAiOptions);
        _localAi = new LocalAiProvider(localAiBackend, localAiOptions, http);

        _googleDictionary = new DictionaryLookupProvider(new GoogleDictionary(client), "Google Web");
        _bingDictionary = new DictionaryLookupProvider(new BingDictionary(client), "Bing");
        _microsoftDictionary = new DictionaryLookupProvider(new MicrosoftDictionary(client), "Microsoft");
        _youdaoDictionary = new DictionaryLookupProvider(new YoudaoDictionary(client), "Youdao");
    }

    /// <summary>
    /// The engine a caller that has not said otherwise gets: whatever the user last chose in the
    /// places that share one preference — 設定, 文字翻譯 and the capture toolbar.
    /// </summary>
    private static TranslationProvider Saved => SettingsService.Instance.Current.Provider;

    internal Task KeepGoogleConnectionWarmAsync(CancellationToken cancellationToken) =>
        _googleConnectionKeepAlive.RunAsync(cancellationToken);

    internal Task PreconnectAsync(TranslationProvider? provider = null, CancellationToken cancellationToken = default) =>
        _googleConnectionKeepAlive.PreconnectAsync(provider ?? Saved, cancellationToken);

    // Keep the concrete endpoint the user selected. Failures never start another engine.
    private ITranslationProvider Selected(TranslationProvider provider) => provider switch
    {
        TranslationProvider.Google or TranslationProvider.Google2 => _google,
        TranslationProvider.GoogleChrome => _googleChrome,
        TranslationProvider.Bing => _bing,
        TranslationProvider.Microsoft => _microsoft,
        TranslationProvider.Youdao => _youdao,
        TranslationProvider.TranSmart => _tranSmart,
        TranslationProvider.Yandex => _yandex,
        TranslationProvider.DeepL => _deepL,
        TranslationProvider.OpenAI => _openAi,
        TranslationProvider.LocalAI => _localAi,
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null),
    };

    private DictionaryLookupProvider? DictionaryProvider(TranslationProvider provider) => provider switch
    {
        TranslationProvider.Google => _googleDictionary,
        TranslationProvider.Bing => _bingDictionary,
        TranslationProvider.Microsoft => _microsoftDictionary,
        TranslationProvider.Youdao => _youdaoDictionary,
        _ => null,
    };

    public bool RequiresApiKey => Selected(Saved).RequiresApiKey;

    /// <summary>Whether a specific engine needs an API key, for a caller that chose its own.</summary>
    public bool ProviderRequiresApiKey(TranslationProvider provider) => Selected(provider).RequiresApiKey;

    /// <param name="engine">
    /// Which engine to send to, or null to use the shared preference. 即時翻譯 passes its own: that
    /// page keeps its settings to itself, so the engine it is running with is not necessarily the
    /// one saved, and reading the saved one here would quietly translate with something the user
    /// did not pick.
    /// </param>
    public async Task<(List<TranslatedBlock> Blocks, string DetectedLang)> TranslateAsync(
        List<OcrTextBlock> blocks, string sourceLang, string targetLang, string apiKey,
        CancellationToken cancellationToken = default, TranslationProvider? engine = null,
        TranslationContext? context = null)
    {
        var chosen = engine ?? Saved;
        var result = await Selected(chosen).TranslateAsync(blocks, sourceLang, targetLang, apiKey, cancellationToken, context);
        _googleConnectionKeepAlive.RecordActivity(chosen);
        return result;
    }

    /// <summary>
    /// Has <paramref name="engine"/> ready to answer before the first translation is asked of it:
    /// a model loaded on a server, for 「OpenAI 相容」, and nothing for an engine, which has no
    /// model of ours to load. Throws as the request did.
    /// </summary>
    public Task WarmUpAsync(
        TranslationProvider engine, string sourceLang, string targetLang, CancellationToken cancellationToken = default) =>
        engine switch
        {
            TranslationProvider.OpenAI => _openAi.WarmUpAsync(sourceLang, targetLang, cancellationToken),
            TranslationProvider.LocalAI => _localAi.WarmUpAsync(cancellationToken),
            _ => Task.CompletedTask,
        };

    /// <summary>
    /// Looks up rich dictionary data only when the caller explicitly asks for it. Normal translation,
    /// screenshot translation and realtime translation keep their existing request count and latency.
    /// </summary>
    public async Task<DictionaryLookupData?> LookupDictionaryAsync(
        string text, string sourceLang, string targetLang,
        CancellationToken cancellationToken = default, TranslationProvider? engine = null)
    {
        if (!DictionaryLookupEligibility.IsEligible(text))
            return null;

        var lookupText = text.Trim();
        var step = DictionaryLookupPlan.Build(engine ?? Saved, sourceLang, targetLang);
        if (step is null) return null;

        var provider = DictionaryProvider(step.Provider);
        if (provider is null) return null;

        var requestText = step.ConvertSourceToSimplified
            ? DictionarySimplifiedChineseConverter.Convert(lookupText)
            : lookupText;

        DictionaryLookupData? result;
        try
        {
            result = await provider.LookupDictionaryAsync(
                requestText, step.SourceLanguage, step.TargetLanguage, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Log.Debug("字典 {Provider} {Source}→{Target} 失敗：{Error}",
                step.Provider, step.SourceLanguage, step.TargetLanguage, ex.Message);
            throw;
        }

        if (result is null)
        {
            Log.Debug("字典 {Provider} {Source}→{Target} 沒有內容",
                step.Provider, step.SourceLanguage, step.TargetLanguage);
            return null;
        }

        return PrepareDictionaryResult(result, lookupText, step.ConvertToTraditional);
    }

    internal static DictionaryLookupData PrepareDictionaryResult(
        DictionaryLookupData result, string originalText, bool convertToTraditional)
    {
        var prepared = convertToTraditional
            ? DictionaryTraditionalChineseConverter.Convert(result)
            : result;
        return prepared with { Headword = originalText };
    }
}
