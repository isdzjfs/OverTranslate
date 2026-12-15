using System.Windows;
using OverTranslate.Services.Ocr;

namespace OverTranslate.Services;

/// <summary>
/// Keeps the repaired <see cref="CaptureBubbleBackdrop"/> for the last capture crop under the exact
/// same key as <see cref="CaptureOcrReuse"/>: same capture window, physical selection region,
/// normalized source language, text direction, and (for horizontal text) layout mode.
/// </summary>
/// <remarks>
/// Background repair depends only on the source pixels and the recognised source boxes, never on the
/// target language, translation provider, or <see cref="Layout.OverlayLayoutIntent"/>. Re-translating
/// the same capture into another language or with another engine reuses both the repaired backdrop
/// and its cached blurred plates without re-cropping or re-inpainting.
/// </remarks>
internal sealed class CaptureBackdropReuse
{
    private sealed record Entry(
        object Capture,
        Rect Region,
        string Language,
        bool VerticalText,
        CaptureLayoutMode LayoutMode,
        CaptureBubbleBackdrop Backdrop);

    private Entry? _last;

    public bool TryGet(
        object capture,
        Rect region,
        string sourceLanguage,
        bool verticalText,
        CaptureLayoutMode layoutMode,
        out CaptureBubbleBackdrop? backdrop)
    {
        if (_last is { } last &&
            ReferenceEquals(last.Capture, capture) &&
            last.Region == region &&
            last.Language == OcrLanguageRouter.Normalize(sourceLanguage) &&
            last.VerticalText == verticalText &&
            (verticalText || last.LayoutMode == layoutMode))
        {
            backdrop = last.Backdrop;
            return true;
        }

        backdrop = null;
        return false;
    }

    public void Remember(
        object capture,
        Rect region,
        string sourceLanguage,
        bool verticalText,
        CaptureLayoutMode layoutMode,
        CaptureBubbleBackdrop? backdrop)
    {
        _last = backdrop is null
            ? null
            : new Entry(capture, region, OcrLanguageRouter.Normalize(sourceLanguage), verticalText, layoutMode, backdrop);
    }

    public void Clear() => _last = null;
}
