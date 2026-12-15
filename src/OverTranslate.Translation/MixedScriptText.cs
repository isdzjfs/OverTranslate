using System.Text.RegularExpressions;

namespace OverTranslate.Translation;

/// <summary>
/// Finds the sentence a detector left alone because of the label in front of it: 「角色名稱：艾莉絲
/// She has been waiting…」, read as Chinese and handed back whole when Chinese is what was asked for.
/// </summary>
/// <remarks>
/// <para>Measured on 「Google 翻譯 (Web)」 and 「(RPC)」 (2026-09-28); Chrome, Microsoft and Bing
/// translate the same texts. Given <c>sl=en</c>, both Google endpoints translate them too. What the
/// endpoint says it detected is no help in telling these apart: Web read that sentence as
/// <c>en</c> and still left it, read 「提示：Press any key to continue」 as <c>zh-CN</c>, and read
/// 「這個 API 要怎麼用」 — rightly left as it is — as <c>en</c>. So the text is looked at instead: a
/// few words of Latin script beside some Chinese, Japanese or Korean, still there word for word in
/// the answer.</para>
///
/// <para>Only when the rest was left alone as well, or the engine read the text as the language it
/// was asked for (a simplified label comes back in traditional characters, its sentence
/// untouched). A Japanese label that was translated, beside an English sentence that was not, is
/// the other thing: asking again with the sentence's language would lose the label's translation
/// to gain the sentence's.</para>
/// </remarks>
internal static partial class MixedScriptText
{
    /// <summary>Enough Chinese, Japanese or Korean for the text to be mixed at all.</summary>
    private const int MinimumCloseSetCharacters = 2;

    /// <summary>
    /// Enough of a sentence that leaving it is a miss: 「Press any key to continue」 is five words
    /// and twenty-one letters, while <c>API</c>, <c>Lv.5</c> and a name are well under.
    /// </summary>
    private const int MinimumWords = 3;
    private const int MinimumLetters = 12;

    private static readonly char[] Trimmed =
        [' ', '\t', '\r', '\n', '\'', '’', '-', '.', ',', '!', '?', ';', ':', '"', '(', ')', '&', '/'];

    private const string OuterTokenTrim = "()[]{}\"'’`,;:!?.-/&";

    // Non-prose technical tokens masked before span extraction so URLs, file paths and CLI flags
    // never trigger false-positive rescue RTTs or get pulled into a prose clause.
    [GeneratedRegex(
        @"(?:https?|ftp|file)://[^\s\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF)\]\}>""']+|" +
        @"(?<![A-Za-z0-9._-])www\.[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+(?:/[^\s\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF)\]\}>""']*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_])[A-Za-z]:\\(?:[^\\/\r\n\t<>:""|?*\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF]+\\)*[^\\/\s<>:""|?*\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF)\]\}>""';,]*|" +
        @"(?<![A-Za-z0-9_])[A-Za-z]:/(?:[A-Za-z0-9._()+-]+(?: [A-Za-z0-9._()+-]+){0,2}/)*[A-Za-z0-9._+-]*|" +
        @"(?<![A-Za-z0-9_])\\\\[^\\/\s<>:""|?*\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF]+\\(?:[^\\/\r\n\t<>:""|?*\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF]+\\)*[^\\/\s<>:""|?*\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF)\]\}>""';,]*",
        RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathPattern();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_./~])(?:~|\.\.?)?/(?:[A-Za-z0-9._+-]+/)+[A-Za-z0-9._+-]*|" +
        @"(?<![A-Za-z0-9_./])[A-Za-z0-9._-]+(?:/[A-Za-z0-9._-]+){2,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex PosixPathPattern();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_-])--[A-Za-z][A-Za-z0-9_-]*(?:=[^\s\u3000-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF\uFF00-\uFFEF)\]\}>""']*)?",
        RegexOptions.CultureInvariant)]
    private static partial Regex CliFlagPattern();

    /// <returns>
    /// The Latin-script clause the answer left as it was, or null when the answer is not one of these.
    /// </returns>
    public static string? UntranslatedClause(string text, TextTranslation answer, string targetLanguage)
    {
        var clause = LatinClause(text);
        if (clause is null || !answer.Text.Contains(clause, StringComparison.OrdinalIgnoreCase))
            return null;

        var untouched = string.Equals(answer.Text.Trim(), text.Trim(), StringComparison.Ordinal);
        if (untouched || SameLanguage(answer.DetectedLanguage, targetLanguage))
            return clause;

        // Google (Web) converts a Traditional Chinese label to Simplified and still reports "en",
        // leaving the Latin sentence untouched. When translating into Chinese and the text carries
        // Han characters without kana/Hangul (and was not detected as Japanese or Korean), rescue
        // the untouched Latin clause too.
        if (SameLanguage(targetLanguage, "zh") &&
            !SameLanguage(answer.DetectedLanguage, "ja") &&
            !SameLanguage(answer.DetectedLanguage, "ko") &&
            text.Any(IsHan) && !text.Any(IsKanaOrHangul))
            return clause;

        return null;
    }

    /// <summary>
    /// Reuses the probe request's translation directly in place of <paramref name="clause"/> when
    /// it is provably safe to skip the third full-piece request.
    /// </summary>
    /// <remarks>
    /// Direct splicing is only permitted when all of the following hold:
    /// (a) <paramref name="clause"/> is the sole untranslated Latin span in <paramref name="answer"/>
    /// (no second Latin clause or stray multi-letter Latin word remains outside it);
    /// (b) <paramref name="clause"/> occurs unambiguously once on non-letter boundaries and the probe
    /// returned a non-empty, non-untranslated translation that genuinely differs from the clause;
    /// (c) the non-Latin part is already in <paramref name="targetLanguage"/> (including exact
    /// Simplified/Traditional Chinese parity or already-converted Han from the first request, with no
    /// untranslated kana/Hangul).
    /// </remarks>
    internal static bool TrySpliceProbe(
        string piece, TextTranslation answer, string clause, TextTranslation probe, string targetLanguage,
        out string spliced)
    {
        spliced = "";

        if (probe.Untranslated || string.IsNullOrWhiteSpace(probe.Text))
            return false;

        var replacement = probe.Text.Trim();
        if (string.Equals(replacement, clause.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        var text = answer.Text;
        var index = text.IndexOf(clause, StringComparison.OrdinalIgnoreCase);
        if (index < 0 || text.IndexOf(clause, index + 1, StringComparison.OrdinalIgnoreCase) >= 0)
            return false;

        var end = index + clause.Length;
        if ((index > 0 && IsLatinLetter(text[index - 1])) ||
            (end < text.Length && IsLatinLetter(text[end])))
            return false;

        var before = text.AsSpan(0, index);
        var after = text.AsSpan(end);

        // Guardrail (a): ensure no second Latin clause, stray multi-letter Latin word, or foreign
        // non-CJK script (e.g. Cyrillic/Arabic) remains outside the single matched clause.
        if (HasUntranslatedLatinWord(before) || HasUntranslatedLatinWord(after) ||
            ContainsForeignScriptLetter(before) || ContainsForeignScriptLetter(after))
            return false;

        // Guardrail (c): ensure the surrounding non-Latin text is already in the target language.
        if (!IsNonLatinAlreadyTarget(piece, answer, before, after, targetLanguage))
            return false;

        spliced = SpliceWithPunctuation(before, replacement, after, targetLanguage);
        return true;
    }

    /// <summary>
    /// The longest prose run of Latin script in a text that also has Chinese, Japanese or Korean in it,
    /// if it is long enough to be a sentence. Technical tokens (URLs, paths, CLI flags, code
    /// identifiers) are excluded so they do not trigger false-positive rescue requests.
    /// </summary>
    internal static string? LatinClause(string text)
    {
        if (text.Count(IsCloseSet) < MinimumCloseSetCharacters) return null;

        var masked = MaskTechnicalSpans(text);
        string? best = null;
        var bestProseLetters = 0;
        var start = -1;

        for (var i = 0; i <= text.Length; i++)
        {
            var isPart = i < text.Length && (masked is null ? IsClausePart(text[i]) : masked[i] != '\0' && IsClausePart(masked[i]));
            if (isPart)
            {
                if (start < 0) start = i;
                continue;
            }

            if (start < 0) continue;
            var span = text[start..i].Trim(Trimmed);
            start = -1;

            var (proseWords, proseLetters) = CountProseWordsAndLetters(span);
            if (proseWords >= MinimumWords && proseLetters >= MinimumLetters && proseLetters > bestProseLetters)
            {
                best = span;
                bestProseLetters = proseLetters;
            }
        }

        return best;
    }

    /// <summary>Whether two language codes name the same language, script and region aside.</summary>
    public static bool SameLanguage(string a, string b) =>
        a.Length > 0 && b.Length > 0 &&
        string.Equals(BaseOf(a), BaseOf(b), StringComparison.OrdinalIgnoreCase);

    private static char[]? MaskTechnicalSpans(string text)
    {
        char[]? buffer = null;
        Mask(UrlPattern(), text, ref buffer);
        Mask(WindowsPathPattern(), text, ref buffer);
        Mask(PosixPathPattern(), text, ref buffer);
        Mask(CliFlagPattern(), text, ref buffer);
        return buffer;

        static void Mask(Regex regex, string input, ref char[]? buf)
        {
            foreach (ValueMatch match in regex.EnumerateMatches(input))
            {
                buf ??= input.ToCharArray();
                buf.AsSpan(match.Index, match.Length).Fill('\0');
            }
        }
    }

    private static (int Words, int Letters) CountProseWordsAndLetters(string span)
    {
        if (span.Length == 0) return (0, 0);

        var words = 0;
        var letters = 0;
        var tokenStart = -1;

        for (var i = 0; i <= span.Length; i++)
        {
            if (i < span.Length && !char.IsWhiteSpace(span[i]))
            {
                if (tokenStart < 0) tokenStart = i;
                continue;
            }

            if (tokenStart < 0) continue;
            var token = span.AsSpan(tokenStart, i - tokenStart);
            tokenStart = -1;

            if (IsCodeIdentifier(token)) continue;

            var tokenLetters = 0;
            foreach (var c in token)
                if (IsLatinLetter(c)) tokenLetters++;

            if (tokenLetters >= 2) words++;
            letters += tokenLetters;
        }

        return (words, letters);
    }

    private static bool IsCodeIdentifier(ReadOnlySpan<char> token)
    {
        var core = token.Trim(OuterTokenTrim);
        if (core.Length == 0) return false;

        // Strip English possessive suffix so "player's" or "Google's" stays normal prose.
        if (core.Length >= 3 && core[^2] is '\'' or '’' && core[^1] is 's' or 'S')
            core = core[..^2];

        var hasLatin = false;
        var hasLower = false;
        var hasLowerToUpper = false;
        var hasUpperRunToLower = false;
        var hasDigitToUpper = false;
        var hasUnderscore = false;
        var hasInternalDot = false;
        var hasInlineCall = false;

        for (var i = 0; i < core.Length; i++)
        {
            var c = core[i];
            if (IsLatinLetter(c)) hasLatin = true;
            if (c is >= 'a' and <= 'z') hasLower = true;
            if (c == '_') hasUnderscore = true;

            if (c == '.' && i > 0 && i < core.Length - 1 &&
                IsIdentifierChar(core[i - 1]) && IsIdentifierChar(core[i + 1]))
            {
                hasInternalDot = true;
            }

            if (c == '(' && i > 0 && IsIdentifierChar(core[i - 1]))
                hasInlineCall = true;

            if (i > 0)
            {
                var prev = core[i - 1];
                if (prev is >= 'a' and <= 'z' && c is >= 'A' and <= 'Z')
                    hasLowerToUpper = true;
                else if (prev is >= '0' and <= '9' && c is >= 'A' and <= 'Z')
                    hasDigitToUpper = true;
                else if (i >= 2 && core[i - 2] is >= 'A' and <= 'Z' && prev is >= 'A' and <= 'Z' && c is >= 'a' and <= 'z')
                    hasUpperRunToLower = true;
            }
        }

        if (!hasLatin) return false;

        return hasUnderscore || hasInternalDot || hasInlineCall ||
               hasLowerToUpper || hasUpperRunToLower || (hasLower && hasDigitToUpper);
    }

    private static bool IsIdentifierChar(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_';

    private static bool HasUntranslatedLatinWord(ReadOnlySpan<char> span)
    {
        var tokenLetters = 0;
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (char.IsWhiteSpace(c) || IsCloseSet(c))
            {
                if (tokenLetters >= 2) return true;
                tokenLetters = 0;
                continue;
            }

            if (IsLatinLetter(c)) tokenLetters++;
        }

        return tokenLetters >= 2;
    }

    private static bool IsNonLatinAlreadyTarget(
        string piece, TextTranslation answer, ReadOnlySpan<char> before, ReadOnlySpan<char> after,
        string targetLanguage)
    {
        if (SameLanguage(targetLanguage, "zh"))
        {
            // Never directly splice when Japanese kana or Korean Hangul is present, or when the
            // engine detected Japanese/Korean: those non-Latin parts still need translation.
            if (piece.Any(IsKanaOrHangul) || answer.Text.Any(IsKanaOrHangul) ||
                SameLanguage(answer.DetectedLanguage, "ja") || SameLanguage(answer.DetectedLanguage, "ko"))
                return false;

            if (!ContainsHan(before) && !ContainsHan(after))
                return false;

            // Safe if RTT #1 already converted Han characters into the target Chinese script
            // (e.g. zh-Hant -> zh-Hans even when Google Web misreports "en"), or if RTT #1
            // explicitly detected the exact same Chinese script variant as the target.
            if (!HanSequenceEquals(piece, answer.Text))
                return true;

            var targetScript = ChineseScript(targetLanguage);
            return targetScript.Length > 0 &&
                   string.Equals(ChineseScript(answer.DetectedLanguage), targetScript, StringComparison.Ordinal);
        }

        if (SameLanguage(targetLanguage, "ja"))
        {
            if (piece.Any(IsHangul) || answer.Text.Any(IsHangul))
                return false;

            if (!ContainsCloseSet(before) && !ContainsCloseSet(after))
                return false;

            return SameLanguage(answer.DetectedLanguage, "ja");
        }

        if (SameLanguage(targetLanguage, "ko"))
        {
            if (piece.Any(IsKana) || answer.Text.Any(IsKana) || piece.Any(IsHan) || answer.Text.Any(IsHan))
                return false;

            if (!ContainsHangul(before) && !ContainsHangul(after))
                return false;

            return SameLanguage(answer.DetectedLanguage, "ko");
        }

        return false;
    }

    private static string SpliceWithPunctuation(
        ReadOnlySpan<char> before, string replacement, ReadOnlySpan<char> after, string targetLanguage)
    {
        if (after.Length > 0 && after[0] is '.' or '!' or '?')
        {
            var isSingleTerminal = after.Length == 1 ||
                (after[1] is not ('.' or '!' or '?') && !(after[0] == '.' && char.IsAsciiDigit(after[1])));

            if (isSingleTerminal)
            {
                var last = replacement[^1];
                var matchesExisting = after[0] switch
                {
                    '.' => last is '.' or '。',
                    '!' => last is '!' or '！',
                    '?' => last is '?' or '？',
                    _ => false,
                };
                if (matchesExisting)
                    return string.Concat(before, replacement, after[1..]);

                if (SameLanguage(targetLanguage, "zh") || SameLanguage(targetLanguage, "ja"))
                {
                    var fullWidth = after[0] switch { '.' => "。", '!' => "！", _ => "？" };
                    return string.Concat(before, replacement, fullWidth, after[1..]);
                }
            }
        }

        return string.Concat(before, replacement, after);
    }

    private static string ChineseScript(string code) =>
        code.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
        code.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)
            ? "zh-TW"
            : SameLanguage(code, "zh") ? "zh-CN" : "";

    private static bool HanSequenceEquals(string a, string b)
    {
        var ia = 0;
        var ib = 0;
        while (true)
        {
            while (ia < a.Length && !IsHan(a[ia])) ia++;
            while (ib < b.Length && !IsHan(b[ib])) ib++;
            if (ia == a.Length || ib == b.Length)
                return ia == a.Length && ib == b.Length;
            if (a[ia] != b[ib])
                return false;
            ia++;
            ib++;
        }
    }

    private static bool ContainsForeignScriptLetter(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
            if (char.IsLetter(c) && !IsCloseSet(c) && !IsLatinLetter(c)) return true;
        return false;
    }

    private static bool ContainsHan(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
            if (IsHan(c)) return true;
        return false;
    }

    private static bool ContainsHangul(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
            if (IsHangul(c)) return true;
        return false;
    }

    private static bool ContainsCloseSet(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
            if (IsCloseSet(c)) return true;
        return false;
    }

    private static string BaseOf(string code)
    {
        var dash = code.IndexOf('-');
        return dash < 0 ? code : code[..dash];
    }

    // Latin letters with their accents, so a French or German sentence counts as much as English.
    private static bool IsLatinLetter(char c) => char.IsLetter(c) && c <= 'ɏ';

    private static bool IsClausePart(char c) =>
        IsLatinLetter(c) || c is >= '0' and <= '9' or '_' || Array.IndexOf(Trimmed, c) >= 0;

    private static bool IsHan(char c) =>
        c is >= '㐀' and <= '鿿'    // Han, with Extension A
            or >= '豈' and <= '﫿';   // compatibility ideographs

    private static bool IsKana(char c) => c is >= '぀' and <= 'ヿ';

    private static bool IsHangul(char c) => c is >= '가' and <= '힯';

    private static bool IsKanaOrHangul(char c) => IsKana(c) || IsHangul(c);

    private static bool IsCloseSet(char c) => IsHan(c) || IsKanaOrHangul(c);
}
