using OverTranslate.Models;

namespace OverTranslate.Services;

internal sealed record DictionaryLookupStep(
    TranslationProvider Provider,
    string SourceLanguage,
    string TargetLanguage,
    bool ConvertSourceToSimplified,
    bool ConvertToTraditional);

internal static class DictionaryLookupPlan
{
    internal static DictionaryLookupStep? Build(
        TranslationProvider selectedProvider, string sourceLanguage, string targetLanguage)
    {
        // A provider without its own dictionary leaves the optional dictionary panel empty.
        // Looking up another provider here would silently send the user's text elsewhere.
        var provider = selectedProvider switch
        {
            TranslationProvider.Google or TranslationProvider.Google2 => TranslationProvider.Google,
            TranslationProvider.Microsoft => TranslationProvider.Microsoft,
            TranslationProvider.Bing => TranslationProvider.Bing,
            TranslationProvider.Youdao => TranslationProvider.Youdao,
            _ => (TranslationProvider?)null,
        };

        if (provider is null)
            return null;

        var convertSource = sourceLanguage.Equals("ZH-HANT", StringComparison.OrdinalIgnoreCase) &&
            (provider is TranslationProvider.Microsoft or TranslationProvider.Bing);
        var convertTarget = targetLanguage.Equals("ZH-HANT", StringComparison.OrdinalIgnoreCase) &&
            (provider is TranslationProvider.Microsoft or TranslationProvider.Bing);

        return new DictionaryLookupStep(
            provider.Value,
            convertSource ? "ZH-HANS" : sourceLanguage,
            convertTarget ? "ZH-HANS" : targetLanguage,
            convertSource,
            convertSource || convertTarget);
    }
}
