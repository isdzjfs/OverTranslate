using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using NLog;

namespace OverTranslate.Translation;

/// <summary>
/// What every engine here has in common: cutting long texts, packing the pieces into as few
/// requests as the engine allows, sending them, and putting the answers back where they belong.
/// </summary>
/// <remarks>
/// <para>An engine only says how much one request may carry and how to send one. Everything
/// between a list of texts and a list of translations is the same work for all of them, and doing
/// it once is what makes "one request per screen" a property of the library rather than something
/// each engine has to get right on its own.</para>
///
/// <para>Texts are packed in order and never reordered. Filling requests tighter by shuffling
/// would save a request now and then, and cost the property that makes a failure easy to reason
/// about: the texts one request carried are a contiguous run of the screen.</para>
/// </remarks>
public abstract class BatchTranslator(HttpClient http) : ITextTranslator
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    protected HttpClient Http { get; } = http;

    public abstract string Name { get; }

    /// <summary>The most pieces one request may carry.</summary>
    protected abstract int MaxItemsPerRequest { get; }

    /// <summary>The most characters (<see cref="string.Length"/>) one request may carry in total.</summary>
    protected abstract int MaxCharactersPerRequest { get; }

    /// <summary>
    /// Whether this engine's detector leaves a sentence untranslated for the label in front of it,
    /// so that detected pieces are checked for it and asked again — see <see cref="MixedScriptText"/>.
    /// </summary>
    protected virtual bool RescuesMixedScript => false;

    /// <summary>The longest piece a text is cut into — see <see cref="TranslationRequestChunks"/>.</summary>
    protected virtual int MaxCharactersPerPiece => TranslationRequestChunks.SafeMaxCharacters;

    /// <summary>Cuts one text into the pieces that are actually sent.</summary>
    /// <remarks>Never called with a blank text; those are not sent at all.</remarks>
    private protected virtual IReadOnlyList<TranslationRequestChunk> Split(string text) =>
        TranslationRequestChunks.Split(text, MaxCharactersPerPiece);

    private static readonly Regex ParagraphBreak = new(@"\r?\n[ \t]*\r?\n\s*", RegexOptions.Compiled);
    private static readonly Regex LineBreak = new(@"[ \t]*\r?\n[ \t]*", RegexOptions.Compiled);

    /// <summary>
    /// For an engine that loses blank lines: every paragraph becomes pieces of its own, and the
    /// blank line between two paragraphs is put back by <see cref="TranslationRequestChunks.Join"/>.
    /// </summary>
    /// <param name="joinLines">
    /// Also turn a lone line break into a space, for an engine that would read it as one anyway.
    /// </param>
    private protected IReadOnlyList<TranslationRequestChunk> SplitParagraphs(string text, bool joinLines)
    {
        var paragraphs = ParagraphBreak.Split(text.Trim())
            .Select(paragraph => joinLines ? LineBreak.Replace(paragraph, " ") : paragraph)
            .Where(paragraph => paragraph.Length > 0)
            .ToList();

        var pieces = new List<TranslationRequestChunk>();
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var chunks = TranslationRequestChunks.Split(paragraphs[i], MaxCharactersPerPiece);

            // The last piece of a paragraph is followed by the next paragraph, and says so; within
            // a paragraph the chunker's own boundaries stand.
            if (i < paragraphs.Count - 1)
                chunks[^1] = chunks[^1] with { BoundaryAfter = TranslationChunkBoundary.Paragraph };

            pieces.AddRange(chunks);
        }

        return pieces;
    }

    /// <summary>
    /// For an engine that reads a line break inside a text as the end of a sentence: every
    /// paragraph becomes pieces of its own, as in <see cref="SplitParagraphs"/>, and the lines
    /// within each are joined — see <see cref="JoinLines"/>.
    /// </summary>
    /// <remarks>
    /// Where <c>joinLines: true</c> always joins with a space, this joins two lines of Chinese or
    /// Japanese with nothing, which is how they would have been written on one line. TranSmart
    /// turned 「おはよう⏎ございます」 into 「早上好，早上好。⏎是的，先生。」 and gives 「おはようございます」
    /// back as 「早上好，先生。」 (measured 2026-10-08).
    /// </remarks>
    private protected IReadOnlyList<TranslationRequestChunk> SplitJoiningLines(string text) =>
        SplitParagraphs(text, joinLines: false)
            .Select(chunk => chunk with { Text = JoinLines(chunk.Text) })
            .ToList();

    /// <summary>
    /// One paragraph's lines as one line: a space between words, and nothing between two characters
    /// of a script that sets none.
    /// </summary>
    internal static string JoinLines(string paragraph)
    {
        // Trimmed first, so every break left has a character on either side of it.
        var text = paragraph.Trim();
        return LineBreak.Replace(text, match =>
            IsUnspaced(text[match.Index - 1]) && IsUnspaced(text[match.Index + match.Length]) ? "" : " ");
    }

    /// <remarks>Not Hangul: Korean puts spaces between its words.</remarks>
    private static bool IsUnspaced(char character) =>
        character is >= '⺀' and <= '鿿'    // radicals, kana, bopomofo, Han
            or >= '豈' and <= '﫿'          // compatibility ideographs
            or >= '＀' and <= '￯';         // full-width forms and CJK punctuation

    /// <summary>Sends one request's worth of pieces.</summary>
    /// <returns>
    /// Exactly one entry per piece, in order — a count that does not match is thrown for the
    /// caller. An entry may be null when the engine answered the request but refused that one
    /// piece; an unanswered piece fails the request immediately.
    /// </returns>
    protected abstract Task<IReadOnlyList<TextTranslation?>> SendAsync(
        IReadOnlyList<string> pieces, string targetLanguage, string? sourceLanguage,
        CancellationToken cancellationToken);

    public IReadOnlyList<IReadOnlyList<int>> Plan(IReadOnlyList<string> texts)
    {
        var groups = new List<IReadOnlyList<int>>();
        var current = new List<int>();
        int items = 0, characters = 0;

        for (var i = 0; i < texts.Count; i++)
        {
            var pieces = IsBlank(texts[i]) ? [] : Split(texts[i]);
            var length = pieces.Sum(piece => piece.Text.Length);

            // A text that is more than a request on its own still starts a group of its own rather
            // than being refused: TranslateAsync spreads its pieces over as many requests as it
            // needs, and they rise and fall together.
            if (current.Count > 0 &&
                (items + pieces.Count > MaxItemsPerRequest || characters + length > MaxCharactersPerRequest))
            {
                groups.Add(current);
                current = [];
                items = characters = 0;
            }

            current.Add(i);
            items += pieces.Count;
            characters += length;
        }

        if (current.Count > 0) groups.Add(current);
        return groups;
    }

    public async Task<IReadOnlyList<TextTranslation>> TranslateAsync(
        IReadOnlyList<string> texts, string targetLanguage, string? sourceLanguage = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (texts.Count == 0) return [];

        // Deduplicate exact non-blank texts within the batch before chunking and packing so
        // repeated UI labels are only sent (and rescued) once, while preserving first-seen order.
        var uniqueTexts = new List<string>(texts.Count);
        var uniqueByText = new Dictionary<string, int>(texts.Count, StringComparer.Ordinal);
        var textToUnique = new int[texts.Count];
        for (var t = 0; t < texts.Count; t++)
        {
            var text = texts[t];
            if (IsBlank(text))
            {
                textToUnique[t] = -1;
                continue;
            }

            if (!uniqueByText.TryGetValue(text, out var uniqueIndex))
            {
                uniqueIndex = uniqueTexts.Count;
                uniqueByText[text] = uniqueIndex;
                uniqueTexts.Add(text);
            }

            textToUnique[t] = uniqueIndex;
        }

        var chunks = uniqueTexts
            .Select(Split)
            .ToList();

        // Every piece of every unique text, in order, remembering whose it is.
        var pieces = new List<(int Text, int Piece, string Content)>();
        for (var u = 0; u < uniqueTexts.Count; u++)
            for (var p = 0; p < chunks[u].Count; p++)
                pieces.Add((u, p, chunks[u][p].Text));

        var requests = Pack(pieces.Select(piece => piece.Content).ToList());
        var answers = await Task.WhenAll(requests.Select(range =>
            SendMeasuredAsync(pieces.GetRange(range.Start, range.Count).Select(piece => piece.Content).ToList(),
                targetLanguage, sourceLanguage, cancellationToken)));

        var translated = chunks.Select(c => new string[c.Count]).ToList();
        var detected = new string[uniqueTexts.Count];
        var untranslated = new bool[uniqueTexts.Count];
        for (var r = 0; r < requests.Count; r++)
        {
            for (var k = 0; k < requests[r].Count; k++)
            {
                var (text, piece, _) = pieces[requests[r].Start + k];
                var answer = answers[r][k];
                translated[text][piece] = answer.Text;
                untranslated[text] |= answer.Untranslated;

                // The first piece that names a language speaks for the text; the rest are the same
                // text and a later disagreement is a shorter piece being read with less to go on.
                if (string.IsNullOrEmpty(detected[text])) detected[text] = answer.DetectedLanguage;
            }
        }

        var uniqueResults = new TextTranslation[uniqueTexts.Count];
        for (var u = 0; u < uniqueTexts.Count; u++)
        {
            uniqueResults[u] = chunks[u].Count switch
            {
                // Nothing to translate: the text stands for itself, which is also what every
                // engine answers when handed one.
                0 => new TextTranslation(uniqueTexts[u], ""),
                1 => new TextTranslation(translated[u][0], detected[u] ?? ""),
                _ => new TextTranslation(TranslationRequestChunks.Join(chunks[u], translated[u]), detected[u] ?? ""),
            } with { Untranslated = untranslated[u] };
        }

        // Expand back to every original index so caller order, Untranslated flags and
        // DetectedLanguage.Vote weights stay identical to sending duplicates.
        var results = new TextTranslation[texts.Count];
        for (var t = 0; t < texts.Count; t++)
        {
            var uniqueIndex = textToUnique[t];
            results[t] = uniqueIndex < 0
                ? new TextTranslation(texts[t], "")
                : uniqueResults[uniqueIndex];
        }

        if (chunks.Any(c => c.Count > 1))
        {
            // Where a long text was cut, because a translation that reads oddly at a seam is
            // otherwise indistinguishable from one the engine simply got wrong.
            Log.Debug("{Engine}：{Count} 段文字超過 {Limit} 字，已切段送出",
                Name, chunks.Count(c => c.Count > 1), MaxCharactersPerPiece);
        }

        return results;
    }

    /// <summary>Greedy, in order: each request takes pieces until the next one would not fit.</summary>
    private List<(int Start, int Count)> Pack(IReadOnlyList<string> pieces)
    {
        var requests = new List<(int Start, int Count)>();
        int start = 0, characters = 0;

        for (var i = 0; i < pieces.Count; i++)
        {
            var count = i - start;
            if (count > 0 &&
                (count + 1 > MaxItemsPerRequest || characters + pieces[i].Length > MaxCharactersPerRequest))
            {
                requests.Add((start, count));
                start = i;
                characters = 0;
            }

            characters += pieces[i].Length;
        }

        if (pieces.Count > start) requests.Add((start, pieces.Count - start));
        return requests;
    }

    /// <summary>
    /// One request, timed and logged, with whatever it threw turned into something a caller can
    /// sort without knowing which engine it came from.
    /// </summary>
    /// <remarks>
    /// Logs sizes, timings and outcomes, never the text. What is sent is what the user had on
    /// screen, and logs travel in diagnostic bundles; how many texts, how long and how it ended is
    /// what tells a slow engine from a failing one, which is the question these lines are for.
    /// </remarks>
    private async Task<IReadOnlyList<TextTranslation>> SendMeasuredAsync(
        IReadOnlyList<string> pieces, string targetLanguage, string? sourceLanguage,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var characters = pieces.Sum(piece => piece.Length);

        try
        {
            var answers = await SendCheckedAsync(pieces, targetLanguage, sourceLanguage, cancellationToken);

            var missing = Enumerable.Range(0, pieces.Count).Count(i => Unanswered(pieces[i], answers[i]));
            if (missing > 0)
                throw new TranslationEngineException(Name, $"left {missing} of {pieces.Count} texts unanswered");

            if (sourceLanguage is null && RescuesMixedScript)
                await RescueMixedScriptAsync(pieces, answers, targetLanguage, cancellationToken);

            Log.Debug("{Engine}：{Items} 格 {Characters} 字，{Elapsed} ms",
                Name, pieces.Count, characters, Elapsed(started));
            return answers!;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failure = ex switch
            {
                TranslationEngineException engine => engine,
                HttpRequestException http => new TranslationEngineException(
                    Name, $"request failed ({http.HttpRequestError})", http.StatusCode, http),

                // Not the caller's token, so HttpClient's own timeout.
                OperationCanceledException timeout => new TranslationEngineException(
                    Name, "timed out", null, timeout),

                JsonException or InvalidOperationException or KeyNotFoundException
                    or IndexOutOfRangeException or FormatException => new TranslationEngineException(
                    Name, $"unreadable answer ({ex.GetType().Name})", null, ex),

                _ => null,
            };

            Log.Info("{Engine} 失敗：{Items} 格 {Characters} 字，{Elapsed} ms，{Status}，{Reason}",
                Name, pieces.Count, characters, Elapsed(started),
                failure?.StatusCode is { } status ? (int)status : "-",
                failure?.Message ?? ex.GetType().Name);

            if (failure is null || ReferenceEquals(failure, ex)) throw;
            throw failure;
        }
    }

    private async Task<TextTranslation?[]> SendCheckedAsync(
        IReadOnlyList<string> pieces, string targetLanguage, string? sourceLanguage,
        CancellationToken cancellationToken)
    {
        var answers = await SendAsync(pieces, targetLanguage, sourceLanguage, cancellationToken);

        // Positional, so a count that does not match cannot be lined up with anything — which
        // answer belongs to which text is exactly what would be guessed.
        if (answers.Count != pieces.Count)
            throw new TranslationEngineException(Name, $"answered {answers.Count} of {pieces.Count} texts");

        return [.. answers];
    }

    /// <summary>
    /// Asks again for the pieces whose sentence was left in the original, in that sentence's
    /// language — see <see cref="MixedScriptText"/>.
    /// </summary>
    /// <remarks>
    /// <para>More requests only when there is such a piece: the sentences on their own, for
    /// the language each is in — Latin script is English as often as not, but not always — then the
    /// pieces again, one request per language found.</para>
    ///
    /// <para>The first answer was a good one for everything else in the request, so nothing here is
    /// allowed to fail it. A piece that could not be put right keeps what it had and is marked
    /// <see cref="TextTranslation.Untranslated"/>, which keeps it out of any cache and asked again.
    /// One the second answer still leaves as it was is taken as it stands: that is the engine's
    /// answer, not a failure, and marking it would have it asked for forever.</para>
    /// </remarks>
    private async Task RescueMixedScriptAsync(
        IReadOnlyList<string> pieces, TextTranslation?[] answers, string targetLanguage,
        CancellationToken cancellationToken)
    {
        var suspects = new List<(int Index, string Clause)>();
        for (var i = 0; i < pieces.Count; i++)
            if (MixedScriptText.UntranslatedClause(pieces[i], answers[i]!, targetLanguage) is { } clause)
                suspects.Add((i, clause));
        if (suspects.Count == 0) return;

        // Taken off as each is settled; whatever is left at the end could not be.
        var pending = suspects.Select(suspect => suspect.Index).ToHashSet();
        try
        {
            // Deduplicate identical extracted clauses across distinct suspect pieces.
            var uniqueClauses = new List<string>(suspects.Count);
            var clauseToUnique = new Dictionary<string, int>(suspects.Count, StringComparer.Ordinal);
            var suspectToClause = new int[suspects.Count];
            for (var k = 0; k < suspects.Count; k++)
            {
                var clause = suspects[k].Clause;
                if (!clauseToUnique.TryGetValue(clause, out var clauseIndex))
                {
                    clauseIndex = uniqueClauses.Count;
                    clauseToUnique[clause] = clauseIndex;
                    uniqueClauses.Add(clause);
                }

                suspectToClause[k] = clauseIndex;
            }

            var probed = await SendCheckedAsync(uniqueClauses, targetLanguage, null, cancellationToken);

            var splicedCount = 0;
            var byLanguage = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (var k = 0; k < suspects.Count; k++)
            {
                if (probed[suspectToClause[k]] is not { } probe) continue;   // refused: stays pending

                var (index, clause) = suspects[k];

                // A sentence that is in the language asked for, or in none the engine can name, was
                // left because there was nothing to do.
                var language = probe.DetectedLanguage;
                if (language.Length == 0 || MixedScriptText.SameLanguage(language, targetLanguage))
                {
                    pending.Remove(index);
                    continue;
                }

                // Reuse the probe translation directly when provably safe (single Latin clause,
                // unambiguous match, surrounding non-Latin text already in target language) to
                // avoid the third serial RTT.
                if (MixedScriptText.TrySpliceProbe(pieces[index], answers[index]!, clause, probe, targetLanguage, out var spliced))
                {
                    answers[index] = new TextTranslation(spliced, language);
                    pending.Remove(index);
                    splicedCount++;
                    continue;
                }

                if (!byLanguage.TryGetValue(language, out var indices))
                    byLanguage[language] = indices = [];
                indices.Add(index);
            }

            if (byLanguage.Count == 1)
            {
                var (language, indices) = byLanguage.First();
                var again = await SendCheckedAsync(
                    indices.Select(i => pieces[i]).ToList(), targetLanguage, language, cancellationToken);
                ApplyRescued(language, indices, again);
            }
            else if (byLanguage.Count > 1)
            {
                var rescues = await Task.WhenAll(byLanguage.Select(async group =>
                {
                    try
                    {
                        var again = await SendCheckedAsync(
                            group.Value.Select(i => pieces[i]).ToList(), targetLanguage, group.Key, cancellationToken);
                        return (Language: group.Key, Indices: group.Value, Answers: again, Error: (Exception?)null);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        return (Language: group.Key, Indices: group.Value, Answers: (TextTranslation?[]?)null, Error: ex);
                    }
                }));

                foreach (var rescue in rescues)
                {
                    if (rescue.Answers is not null)
                        ApplyRescued(rescue.Language, rescue.Indices, rescue.Answers);
                    else if (rescue.Error is not null)
                        Log.Info("{Engine}：混排文字重送失敗（{Reason}）",
                            Name, rescue.Error is TranslationEngineException ? rescue.Error.Message : rescue.Error.GetType().Name);
                }
            }

            void ApplyRescued(string language, List<int> indices, TextTranslation?[] again)
            {
                for (var k = 0; k < indices.Count; k++)
                {
                    if (Unanswered(pieces[indices[k]], again[k])) continue;
                    answers[indices[k]] = again[k]! with { DetectedLanguage = language };
                    pending.Remove(indices[k]);
                }
            }

            if (splicedCount > 0)
                Log.Debug("{Engine}：{Count} 格混排文字直接複用探測譯文，略過第三次重送", Name, splicedCount);
            if (byLanguage.Count > 0)
                Log.Debug("{Engine}：{Count} 格混排文字的句子沒翻，依句子的語言重送",
                    Name, byLanguage.Sum(group => group.Value.Count));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Info("{Engine}：混排文字重送失敗（{Reason}）",
                Name, ex is TranslationEngineException ? ex.Message : ex.GetType().Name);
        }

        if (pending.Count > 0)
        {
            Log.Info("{Engine}：{Count} 格混排文字沒能重譯，保留首次譯文並標記為未翻譯", Name, pending.Count);
            foreach (var i in pending)
                answers[i] = answers[i]! with { Untranslated = true };
        }
    }

    /// <summary>
    /// No answer, or nothing where there was something to translate.
    /// </summary>
    /// <remarks>
    /// The second is not hypothetical: 「Google 翻譯 (Web)」 has twice answered one line of a batch
    /// with an empty string — the same line alone, and the same batch again, came back fine. Shown,
    /// it is a box with nothing in it, and 即時翻譯 would keep it for the whole session. Blank
    /// pieces are never sent, so a blank answer to a piece is never a real translation.
    /// </remarks>
    private static bool Unanswered(string piece, TextTranslation? answer) =>
        answer is null || (string.IsNullOrWhiteSpace(answer.Text) && !string.IsNullOrWhiteSpace(piece));

    /// <summary>
    /// Sends a request and hands back the body, or throws with the status when there is none worth
    /// reading.
    /// </summary>
    protected async Task<string> ReadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new TranslationEngineException(Name, $"HTTP {(int)response.StatusCode}", response.StatusCode);

        return body;
    }

    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private static bool IsBlank(string text) => string.IsNullOrWhiteSpace(text);

    /// <summary>Reads a JSON string that has to be there.</summary>
    protected static string RequireString(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : throw new FormatException($"expected a string, found {element.ValueKind}");
}
