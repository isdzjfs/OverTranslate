using System.Text.RegularExpressions;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// Whether a line opens the way a chat or log entry does: a timestamp, a channel tag, an @handle,
/// or a speaker's name and colon.
/// </summary>
/// <remarks>
/// Content evidence, for the reason <c>OcrTextBlockGrouper.StartsWithListBullet</c> is: a chat log
/// sets its entries at the leading and edge of a wrapped paragraph, so the geometry reads every
/// entry as the previous one continuing. Nothing continuing a sentence opens with its own speaker.
/// </remarks>
internal static partial class SpeakerLineStart
{
    [GeneratedRegex(@"^\s*[\[【(]\s*\d{1,2}\s*[:：]\s*\d{2}\s*[\]】)]", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampRegex();

    // OCR reads a channel's brackets as 1, I, l, t or | about as often as it reads the brackets.
    // Split into two disjoint-prefix [GeneratedRegex] patterns (bracketed vs OCR-misread prefix) to
    // avoid a .NET 8 RegexGenerator codegen bug (CS0165 on lazyloop_iteration) when a bounded lazy
    // quantifier appears inside an alternation; both start with mutually exclusive prefixes after ^\s*.
    [GeneratedRegex(
        @"^\s*[\[【][^\s:：]{2,18}?[\]】)1|]\s*[^:：;]{1,40}[:：;]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChannelBracketRegex();

    [GeneratedRegex(
        @"^\s*[IlIt][A-Z]{3,12}[1)\]]\s*[^:：;]{1,40}[:：;]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChannelMisreadBracketRegex();

    [GeneratedRegex(@"^\s*@[^\s:：]{1,40}\s*[:：]", RegexOptions.CultureInvariant)]
    private static partial Regex HandleRegex();

    // Not a URL scheme ("https://") or a code declaration ("flex: 1;"): search results and
    // documentation align those on one edge too.
    [GeneratedRegex(@"^\s*[\p{L}\p{N}_][^\s:：,，。!?！？]{0,31}\s*[:：](?!//)(?!.*;\s*$)", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    private static readonly Regex[] Patterns =
        [TimestampRegex(), ChannelBracketRegex(), ChannelMisreadBracketRegex(), HandleRegex(), NameRegex()];

    // The strict forms of a bare name, for the dialogue grouper, where a colon inside a wrapped
    // subtitle is common and cutting the sentence there is worse than missing a chat entry. A Latin
    // name is one capitalised Latin word ("this: never give up" is a sentence); a CJK one is a
    // run of up to eight letters that does not end on a verb of saying or a particle, so
    // 「他回頭對我說：」 and 「也就是說：」 are sentences and 「雲中日：」 is a name.
    [GeneratedRegex(@"^\s*[A-ZÀ-Þ][A-Za-zÀ-ɏ0-9_.'\-]{0,31}\s*[:：](?!//)(?!.*;\s*$)", RegexOptions.CultureInvariant)]
    private static partial Regex LatinNameRegex();

    [GeneratedRegex(
        @"^\s*(?=[^:：]*[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}])" +
        @"[\p{L}\p{N}_ー・]{1,8}(?<![說说道講讲問问答曰云言是はがをにでともの])\s*[:：]",
        RegexOptions.CultureInvariant)]
    private static partial Regex CjkNameRegex();

    private static readonly Regex[] StrictPatterns =
        [TimestampRegex(), ChannelBracketRegex(), ChannelMisreadBracketRegex(), HandleRegex(), LatinNameRegex(), CjkNameRegex()];

    public static bool Opens(string text) => AnyMatches(text, Patterns);

    /// <summary>As <see cref="Opens"/>, but a bare name has to look like a name, not a clause.</summary>
    public static bool OpensUnmistakably(string text) => AnyMatches(text, StrictPatterns);

    /// <summary>A line that is nothing but the speaker, with the message on the rows below it.</summary>
    public static bool IsBareLabel(string text) => IsBareLabel(text, Patterns);

    /// <summary>As <see cref="IsBareLabel(string)"/>, but a bare name has to look like a name, not a clause.</summary>
    public static bool IsUnmistakablyBareLabel(string text) => IsBareLabel(text, StrictPatterns);

    private static bool AnyMatches(string text, Regex[] patterns)
    {
        for (var i = 0; i < patterns.Length; i++)
            if (patterns[i].IsMatch(text))
                return true;
        return false;
    }

    private static bool IsBareLabel(string text, Regex[] patterns)
    {
        var trimmed = text.TrimEnd();
        for (var i = 0; i < patterns.Length; i++)
        {
            var match = patterns[i].Match(trimmed);
            if (match.Success && match.Index + match.Length == trimmed.Length)
                return true;
        }
        return false;
    }
}
