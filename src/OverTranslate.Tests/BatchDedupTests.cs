using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Providers;
using OverTranslate.Translation;
using OverTranslate.Translation.Bing;
using OverTranslate.Translation.Google;
using OverTranslate.Translation.Microsoft;
using Xunit;

namespace OverTranslate.Tests;

public class BatchDedupTests
{
    [Fact]
    public async Task ExactDuplicates_AreSentOnceInFirstSeenOrder_AndExpandedToOriginalPositions()
    {
        var sentBatches = new List<string[]>();
        var handler = new Handler(request =>
        {
            var texts = ParseGoogleWebTexts(request.Body);
            lock (sentBatches) sentBatches.Add(texts);

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                "Confirm" => new[] { "确认", "en" },
                "ATK" => ["攻击力", "en"],
                "Cancel" => ["取消", "en"],
                _ => [t, "en"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(
            ["Confirm", "ATK", "Confirm", "Cancel", "ATK", "Confirm"], "zh-CN");

        Assert.Equal(new[] { "Confirm", "ATK", "Cancel" }, Assert.Single(sentBatches));
        Assert.Equal(["确认", "攻击力", "确认", "取消", "攻击力", "确认"], answers.Select(a => a.Text));
        Assert.All(answers, a => Assert.Equal("en", a.DetectedLanguage));
        Assert.All(answers, a => Assert.False(a.Untranslated));
    }

    [Fact]
    public async Task BingSingleItemEngine_SendsEachUniqueTextOnce()
    {
        const string bingPage =
            """<html><script>var params_AbusePreventionHelper = [1727400000000,"TOKEN0123456789abcdef0123456789ab",3600000];IG:"ABCDEF0123"</script><div data-iid="translator.5077"></div></html>""";

        var translatedInputs = new List<string>();
        var handler = new Handler(request =>
        {
            if (request.Uri.EndsWith("/translator", StringComparison.Ordinal))
                return Text(bingPage);

            var textField = request.Body.Split('&')
                .Single(field => field.StartsWith("text=", StringComparison.Ordinal))["text=".Length..];
            var text = Uri.UnescapeDataString(textField.Replace('+', ' '));
            lock (translatedInputs) translatedInputs.Add(text);

            var translated = text == "Confirm" ? "確認" : "攻擊";
            return Json(JsonSerializer.Serialize(new[]
            {
                new { detectedLanguage = new { language = "en" }, translations = new[] { new { text = translated } } },
            }));
        });
        var engine = new BingTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(["Confirm", "Confirm", "ATK", "Confirm", "ATK"], "zh-TW");

        Assert.Equal(2, translatedInputs.Count);
        Assert.Equal(["確認", "確認", "攻擊", "確認", "攻擊"], answers.Select(a => a.Text));
        Assert.All(answers, a => Assert.Equal("en", a.DetectedLanguage));
    }

    [Fact]
    public async Task DuplicateReduction_PacksFewerHttpRequestsWhenUniqueCountFitsOneBatch()
    {
        var requestPayloads = new List<string[]>();
        var handler = new Handler(request =>
        {
            var texts = JsonDocument.Parse(request.Body).RootElement.EnumerateArray()
                .Select(e => e.GetProperty("Text").GetString()!).ToArray();
            lock (requestPayloads) requestPayloads.Add(texts);

            return Json(JsonSerializer.Serialize(texts.Select(t => new
            {
                detectedLanguage = new { language = "en" },
                translations = new[] { new { text = $"译:{t}" } },
            })));
        });
        var engine = new MicrosoftTranslator(new HttpClient(handler));

        // 40 items would normally split into 2 Microsoft requests (25 + 15), but only 11 are unique.
        var inputs = Enumerable.Repeat("Confirm", 30)
            .Concat(Enumerable.Range(0, 10).Select(i => $"Line {i}"))
            .ToArray();

        var answers = await engine.TranslateAsync(inputs, "zh-CN");

        var sent = Assert.Single(requestPayloads);
        Assert.Equal(11, sent.Length);
        Assert.Equal("Confirm", sent[0]);
        Assert.Equal(inputs.Select(t => $"译:{t}"), answers.Select(a => a.Text));
    }

    [Fact]
    public async Task DetectedLanguageVote_PreservesOriginalDuplicateFrequencyWeights()
    {
        var sentBatches = new List<string[]>();
        var handler = new Handler(request =>
        {
            var texts = ParseGoogleWebTexts(request.Body);
            lock (sentBatches) sentBatches.Add(texts);

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                "Confirm" => new[] { "确认", "en" },
                "こんにちは" => ["你好", "ja"],
                "ありがとう" => ["谢谢", "ja"],
                _ => [t, "en"],
            })));
        });
        var provider = new EngineProvider(new GoogleWebTranslator(new HttpClient(handler)));

        // Unique items have 1 "en" vs 2 "ja", but the original batch has 3 "en" vs 2 "ja".
        // Voting on the expanded results must therefore report "EN", identical to sending duplicates.
        var blocks = new List<OcrTextBlock>
        {
            new("Confirm", new Rect()),
            new("こんにちは", new Rect()),
            new("Confirm", new Rect()),
            new("ありがとう", new Rect()),
            new("Confirm", new Rect()),
        };

        var (translated, detected) = await provider.TranslateAsync(blocks, "AUTO", "ZH-HANS", "");

        Assert.Equal(new[] { "Confirm", "こんにちは", "ありがとう" }, Assert.Single(sentBatches));
        Assert.Equal(["确认", "你好", "确认", "谢谢", "确认"], translated.Select(b => b.TranslatedText));
        Assert.Equal("EN", detected);
    }

    [Fact]
    public async Task CaseSensitiveDuplicatesAndBlanks_AreHandledExactly()
    {
        var sentBatches = new List<string[]>();
        var handler = new Handler(request =>
        {
            var texts = ParseGoogleWebTexts(request.Body);
            lock (sentBatches) sentBatches.Add(texts);
            return Json(JsonSerializer.Serialize(texts.Select(t => new[] { $"<{t}>", "en" })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(["", "Confirm", "confirm", "  ", "Confirm", "\t"], "zh-CN");

        Assert.Equal(new[] { "Confirm", "confirm" }, Assert.Single(sentBatches));
        Assert.Equal(["", "<Confirm>", "<confirm>", "  ", "<Confirm>", "\t"], answers.Select(a => a.Text));
        Assert.Equal(["", "en", "en", "", "en", ""], answers.Select(a => a.DetectedLanguage));
    }

    [Fact]
    public async Task AllBlankBatch_MakesZeroHttpRequests()
    {
        var requests = 0;
        var handler = new Handler(_ =>
        {
            Interlocked.Increment(ref requests);
            return Json("[]");
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(["", "  ", "\r\n"], "zh-CN");

        Assert.Equal(0, requests);
        Assert.Equal(["", "  ", "\r\n"], answers.Select(a => a.Text));
    }

    [Fact]
    public async Task HttpFailureOrEmptyAnswerOnDeduplicatedBatch_FailsOnceWithoutRetry()
    {
        var statusRequests = 0;
        var statusEngine = new GoogleWebTranslator(new HttpClient(new Handler(_ =>
        {
            Interlocked.Increment(ref statusRequests);
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        })));

        var error = await Assert.ThrowsAsync<TranslationEngineException>(() =>
            statusEngine.TranslateAsync(["Confirm", "Confirm", "Confirm"], "zh-CN"));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(1, statusRequests);

        var emptyRequests = 0;
        var emptyEngine = new GoogleWebTranslator(new HttpClient(new Handler(_ =>
        {
            Interlocked.Increment(ref emptyRequests);
            return Json("""[["","en"]]""");
        })));

        await Assert.ThrowsAsync<TranslationEngineException>(() =>
            emptyEngine.TranslateAsync(["Confirm", "Confirm"], "zh-CN"));
        Assert.Equal(1, emptyRequests);
    }

    [Fact]
    public async Task MixedScriptRescue_DeduplicatesRepeatedPiecesAndSharedClauses()
    {
        const string first = "提示：Press any key to continue";
        const string second = "注意：Press any key to continue";
        const string clause = "Press any key to continue";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var sl = request.Uri.Split("sl=")[1].Split('&')[0];
            var texts = ParseGoogleWebTexts(request.Body);
            lock (sent) sent.Add((sl, texts));

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                clause => new[] { "按任意键继续", "en" },
                _ => [t, "zh-CN"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync([first, second, first, second], "zh-CN");

        Assert.Equal(2, sent.Count);
        Assert.Equal(new[] { first, second }, sent[0].Texts);
        Assert.Equal(new[] { clause }, sent[1].Texts);
        Assert.Equal(
            ["提示：按任意键继续", "注意：按任意键继续", "提示：按任意键继续", "注意：按任意键继续"],
            answers.Select(a => a.Text));
        Assert.All(answers, a => Assert.Equal("en", a.DetectedLanguage));
        Assert.All(answers, a => Assert.False(a.Untranslated));
    }

    [Fact]
    public async Task MixedScriptRescueFailure_PropagatesUntranslatedToAllDuplicateIndices()
    {
        const string mixed = "角色名稱：艾莉絲 She has been waiting for you since morning.";
        const string clause = "She has been waiting for you since morning";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var sl = request.Uri.Split("sl=")[1].Split('&')[0];
            var texts = ParseGoogleWebTexts(request.Body);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                "Hello" => new[] { "你好", "en" },
                clause => ["她從早上就在等你了", "en"],
                _ => [t, "en"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync([mixed, "Hello", mixed], "zh-TW");

        Assert.Equal(3, sent.Count);
        Assert.Equal(new[] { mixed, "Hello" }, sent[0].Texts);
        Assert.Equal(new[] { clause }, sent[1].Texts);
        Assert.Equal(new[] { mixed }, sent[2].Texts);
        Assert.Equal([mixed, "你好", mixed], answers.Select(a => a.Text));
        Assert.True(answers[0].Untranslated);
        Assert.False(answers[1].Untranslated);
        Assert.True(answers[2].Untranslated);
    }

    private static string[] ParseGoogleWebTexts(string body) =>
        body.Split('&').Select(field => Uri.UnescapeDataString(field["q=".Length..].Replace('+', ' '))).ToArray();

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    private sealed class Handler(Func<(string Uri, string Body), HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer((request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
    }
}
