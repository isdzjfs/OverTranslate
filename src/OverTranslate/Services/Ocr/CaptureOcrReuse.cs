using System.Windows;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// The last recognition of a capture, kept so that translating the same crop again does not read it
/// again.
/// </summary>
/// <remarks>
/// <para>Recognition is the slowest step of a capture, and the commonest second press of 翻譯 is
/// the same picture into another language — nothing recognition sees has changed. So a result is
/// handed back when everything recognition is given is what it was given last time: the same crop,
/// the same language, the same orientation and the same grouping.</para>
///
/// <para>The crop is told by where it was cut from, not by the bitmap it was cut into. A capture
/// window holds one screenshot for its whole life, so the same window and the same region are the
/// same pixels. The bitmap would not do: 複製原文 hands the frame back to the user when it is done,
/// and the next press of 翻譯 cuts a new bitmap out of the very same region.</para>
/// </remarks>
internal sealed class CaptureOcrReuse
{
    /// <summary>Maximum cached recognition entries kept within a single capture session.</summary>
    internal const int MaxEntries = 8;

    private readonly record struct CacheKey(
        Rect Region,
        string LanguageKey,
        bool VerticalText,
        CaptureLayoutMode LayoutMode);

    private readonly record struct Entry(CacheKey Key, List<OcrTextBlock> Blocks);

    private object? _capture;
    private readonly List<Entry> _entries = new(MaxEntries);

    /// <summary>
    /// Normalizes source language codes that take 100% identical OCR detection, recognition,
    /// filtering, and grouping paths onto one cache key, while keeping languages with distinct
    /// OCR behavior (<c>JA</c>, <c>EN</c>, <c>KO</c>, <c>AUTO</c>) separate.
    /// </summary>
    /// <remarks>
    /// Verified against every language branch in <see cref="OnnxOcrEngine"/>,
    /// <see cref="OcrService"/>, <see cref="SmallKanaReread"/>, and
    /// <see cref="VerticalColumnGrouping"/>:
    /// <list type="bullet">
    /// <item><c>ZH</c> ↔ <c>ZH-HANT</c>: same <c>cjk</c> model, CJK metrics, no small-kana reread, no manga routing.</item>
    /// <item><c>FR</c>/<c>DE</c>/<c>ES</c>/<c>IT</c>/<c>PT</c>: same <c>cjk</c> model, Latin metrics, diacritics preserved (unlike <c>EN</c> which folds diacritics).</item>
    /// <item><c>RU</c> ↔ <c>UK</c>: same <c>cyrillic</c> model, Latin metrics, diacritics folded.</item>
    /// <item><c>JA</c> (small-kana reread + manga vertical), <c>EN</c> (diacritics folded), <c>KO</c> (<c>korean</c> model), and <c>AUTO</c> (automatic per-block metrics + small-kana reread) remain distinct.</item>
    /// </list>
    /// </remarks>
    internal static string NormalizeLanguageKey(string sourceLanguage) =>
        OcrLanguageRouter.Normalize(sourceLanguage) switch
        {
            "ZH" or "ZH-HANT" => "ZH",
            "FR" or "DE" or "ES" or "IT" or "PT" => "LATIN-DIACRITICS",
            "RU" or "UK" => "CYRILLIC",
            var normalized => normalized,
        };

    private static CacheKey MakeKey(
        Rect region, string sourceLanguage, bool verticalText, CaptureLayoutMode layoutMode) =>
        new(
            region,
            NormalizeLanguageKey(sourceLanguage),
            verticalText,
            // Vertical text has one grouping profile of its own and never looks at the mode.
            verticalText ? CaptureLayoutMode.General : layoutMode);

    /// <param name="capture">What holds the screenshot the crop was cut from.</param>
    /// <param name="region">Where in it the crop was cut.</param>
    /// <param name="layoutMode">The mode as recognition receives it, after the application's policy.</param>
    public bool TryGet(
        object capture, Rect region, string sourceLanguage, bool verticalText, CaptureLayoutMode layoutMode,
        out List<OcrTextBlock> blocks)
    {
        if (ReferenceEquals(_capture, capture))
        {
            var key = MakeKey(region, sourceLanguage, verticalText, layoutMode);
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Key != key)
                    continue;

                var hit = _entries[i];
                if (i != _entries.Count - 1)
                {
                    _entries.RemoveAt(i);
                    _entries.Add(hit);
                }
                blocks = hit.Blocks;
                return true;
            }
        }

        blocks = [];
        return false;
    }

    /// <remarks>
    /// Nothing found is not kept: the frame goes back to the user to be redrawn, and whatever comes
    /// next is recognised afresh anyway. Switching to a different capture window clears all slots
    /// from the previous session so old screenshot results are not retained.
    /// </remarks>
    public void Remember(
        object capture, Rect region, string sourceLanguage, bool verticalText, CaptureLayoutMode layoutMode,
        List<OcrTextBlock> blocks)
    {
        if (!ReferenceEquals(_capture, capture))
        {
            _entries.Clear();
            _capture = capture;
        }

        var key = MakeKey(region, sourceLanguage, verticalText, layoutMode);
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Key == key)
            {
                _entries.RemoveAt(i);
                break;
            }
        }

        if (blocks.Count == 0)
            return;

        if (_entries.Count >= MaxEntries)
            _entries.RemoveAt(0);

        _entries.Add(new Entry(key, blocks));
    }

    public void Clear()
    {
        _capture = null;
        _entries.Clear();
    }
}
