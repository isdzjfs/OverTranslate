using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using OverTranslate.Translation;
using OverTranslate.Translation.Google;
using Xunit;

namespace OverTranslate.Tests;

// 「角色名稱：艾莉絲 She has been waiting…」 into Chinese: Google (Web) and (RPC) hand it back as it
// was sent, and translate it given sl=en (measured 2026-09-28). The texts below are the ones
// measured; the answers are canned in the shapes those endpoints gave.
public class MixedScriptRescueTests
{
    private const string Mixed = "角色名稱：艾莉絲 She has been waiting for you since morning.";
    private const string Clause = "She has been waiting for you since morning";
    private const string Rescued = "角色名稱：艾莉絲 她從早上就在等你了。";

    // ---- Which texts count ---------------------------------------------------------------

    [Theory]
    [InlineData(Mixed, Clause)]
    [InlineData("提示：Press any key to continue", "Press any key to continue")]
    [InlineData("キャラ名：アリス She has been waiting.", "She has been waiting")]
    [InlineData("這個 API 要怎麼用", null)]
    [InlineData("Lv.5 艾莉絲", null)]
    [InlineData("123", null)]
    [InlineData("She has been waiting for you since morning.", null)]   // nothing to be mixed with
    [InlineData("中文", null)]
    public void LatinClause_IsASentenceBesideChineseJapaneseOrKorean(string text, string? expected)
    {
        Assert.Equal(expected, MixedScriptText.LatinClause(text));
    }

    [Fact]
    public void ATextLeftWhole_IsASuspect_WhateverTheEngineSaysItDetected()
    {
        // Web read the one as en and the other as zh-CN; both were left.
        Assert.NotNull(MixedScriptText.UntranslatedClause(Mixed, new(Mixed, "en"), "zh-TW"));
        Assert.NotNull(MixedScriptText.UntranslatedClause(
            "提示：Press any key to continue", new("提示：Press any key to continue", "zh-CN"), "zh-TW"));
    }

    // A simplified label comes back in traditional characters, and its sentence as it was.
    [Fact]
    public void ALabelOnlyConverted_IsASuspect_WhenReadAsTheTargetLanguage()
    {
        Assert.NotNull(MixedScriptText.UntranslatedClause(
            "角色名称：艾莉丝 She has been waiting for you since morning.",
            new("角色名稱：艾莉絲 She has been waiting for you since morning.", "zh-CN"), "zh-TW"));
    }

    // Google (Web) converts a traditional Chinese label to simplified while misreporting "en"
    // and leaving the English sentence untranslated.
    [Fact]
    public void ATraditionalLabelConvertedToSimplified_IsASuspect_EvenWhenReportedAsEnglish()
    {
        Assert.Equal(Clause, MixedScriptText.UntranslatedClause(
            Mixed,
            new("角色名称：艾莉丝 She has been waiting for you since morning.", "en"),
            "zh-CN"));
    }

    // A Japanese label that was translated: asking again in English would lose it.
    [Fact]
    public void ALabelTranslatedFromAnotherLanguage_IsNotASuspect()
    {
        Assert.Null(MixedScriptText.UntranslatedClause(
            "アリス：She has been waiting for you since morning.",
            new("愛麗絲：She has been waiting for you since morning.", "ja"), "zh-TW"));
    }

    [Fact]
    public void ASentenceThatWasTranslated_IsNotASuspect()
    {
        Assert.Null(MixedScriptText.UntranslatedClause(Mixed, new(Rescued, "en"), "zh-TW"));
    }

    // ---- Google (Web) --------------------------------------------------------------------

    [Fact]
    public async Task GoogleWeb_AMixedTextLeftAsItWas_IsAskedAgainInItsSentencesLanguage()
    {
        var handler = new Web(probeLanguage: "en");
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(["Hello", Mixed], "zh-TW");

        Assert.Equal(["你好", Rescued], answers.Select(a => a.Text));
        Assert.Equal("en", answers[1].DetectedLanguage);
        Assert.All(answers, a => Assert.False(a.Untranslated));

        Assert.Equal(3, handler.Sent.Count);
        Assert.Equal("auto", handler.Sent[1].Source);
        Assert.Equal(new[] { Clause }, handler.Sent[1].Texts);
        Assert.Equal("en", handler.Sent[2].Source);
        Assert.Equal(new[] { Mixed }, handler.Sent[2].Texts);
    }

    // Latin script is not always English.
    [Fact]
    public async Task GoogleWeb_TheSentencesLanguage_IsWhatTheProbeSays()
    {
        var handler = new Web(probeLanguage: "fr");
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        await engine.TranslateAsync([Mixed], "zh-TW");

        Assert.Equal("fr", handler.Sent[^1].Source);
    }

    [Theory]
    [InlineData("這個 API 要怎麼用")]
    [InlineData("Lv.5 艾莉絲")]
    [InlineData("123")]
    public async Task GoogleWeb_ATextThatIsRightAsItIs_IsSentOnce(string text)
    {
        var handler = new Web(probeLanguage: "en");
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([text], "zh-TW"));

        Assert.Single(handler.Sent);
        Assert.Equal(text, answer.Text);
        Assert.False(answer.Untranslated);
    }

    [Fact]
    public async Task GoogleWeb_ASentenceAlreadyInTheTargetLanguage_IsNotAskedAgain()
    {
        var handler = new Web(probeLanguage: "zh-TW");
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([Mixed], "zh-TW"));

        Assert.Equal(2, handler.Sent.Count);
        Assert.Equal(Mixed, answer.Text);
        Assert.False(answer.Untranslated);
    }

    [Fact]
    public async Task GoogleWeb_AGivenSourceLanguage_IsNotSecondGuessed()
    {
        var handler = new Web(probeLanguage: "en");
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        await engine.TranslateAsync([Mixed], "zh-TW", "zh-TW");

        Assert.Single(handler.Sent);
    }

    // The first answer was good for the rest of the request; the one it could not put right keeps
    // what it had and says so, so a cache does not keep it.
    [Fact]
    public async Task GoogleWeb_ARescueThatFails_KeepsTheFirstAnswerAndMarksIt()
    {
        var handler = new Web(probeLanguage: "en", failGivenSource: true);
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(["Hello", Mixed], "zh-TW");

        Assert.Equal(["你好", Mixed], answers.Select(a => a.Text));
        Assert.False(answers[0].Untranslated);
        Assert.True(answers[1].Untranslated);
    }

    // What the engine answers with the language given is its answer, even unchanged; marking it
    // would have it asked for forever.
    [Fact]
    public async Task GoogleWeb_ARescueThatStillComesBackAsItWas_IsTakenAsItStands()
    {
        var handler = new Web(probeLanguage: "en", rescueAnswer: Mixed);
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([Mixed], "zh-TW"));

        Assert.Equal(Mixed, answer.Text);
        Assert.False(answer.Untranslated);
    }

    [Fact]
    public async Task GoogleWeb_MultipleDetectedLanguages_RescueConcurrentlyAndPreserveSuccessOnPartialFailure()
    {
        const string french = "角色名稱：艾莉絲 Elle attend son ami depuis ce matin.";
        const string frenchClause = "Elle attend son ami depuis ce matin";
        var bothArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rescueCalls = 0;

        var handler = new AsyncHandler(async request =>
        {
            var source = request.Uri.Split("sl=")[1].Split('&')[0];
            var texts = request.Body
                .Split('&').Select(field => Uri.UnescapeDataString(field["q=".Length..].Replace('+', ' '))).ToArray();

            if (source == "auto")
            {
                return Json(JsonSerializer.Serialize(texts.Select(t => t switch
                {
                    Clause => new[] { "她一直在等你", "en" },
                    frenchClause => ["她一直在等朋友", "fr"],
                    // Traditional Chinese labels left untouched with Google Web's "en" misreport
                    // on a Simplified Chinese target cannot safely direct-splice, so step 3 runs.
                    _ => [t, "en"],
                })));
            }

            if (Interlocked.Increment(ref rescueCalls) == 2)
                bothArrived.TrySetResult();

            // Wait until both language rescue calls are in flight simultaneously.
            await bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(2));

            return source == "en"
                ? Json(JsonSerializer.Serialize(new[] { Rescued }))
                : new HttpResponseMessage(HttpStatusCode.BadGateway);
        });

        var engine = new GoogleWebTranslator(new HttpClient(handler));
        var answers = await engine.TranslateAsync([Mixed, french], "zh-CN");

        Assert.Equal(Rescued, answers[0].Text);
        Assert.False(answers[0].Untranslated);
        Assert.Equal("en", answers[0].DetectedLanguage);

        Assert.Equal(french, answers[1].Text);
        Assert.True(answers[1].Untranslated);
    }

    // ---- S4-02: Direct probe reuse, fallback guardrails & technical-token exclusion -------

    [Fact]
    public async Task GoogleWeb_SingleClauseMatchingTargetChinese_ReusesProbeInTwoRequests()
    {
        const string source = "提示：Press any key to continue";
        const string clause = "Press any key to continue";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                "Hello" => new[] { "你好", "en" },
                clause => ["按任意键继续", "en"],
                _ => [t, "zh-CN"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(["Hello", source], "zh-CN");

        Assert.Equal(["你好", "提示：按任意键继续"], answers.Select(a => a.Text));
        Assert.Equal("en", answers[1].DetectedLanguage);
        Assert.All(answers, a => Assert.False(a.Untranslated));
        Assert.Equal(2, sent.Count);
        Assert.Equal("auto", sent[0].Source);
        Assert.Equal("auto", sent[1].Source);
        Assert.Equal(new[] { clause }, sent[1].Texts);
    }

    [Theory]
    [InlineData("提示：Press any key to continue.", "按任意键继续", "zh-CN", "提示：按任意键继续。")]
    [InlineData("提示：Press any key to continue.", "按任意键继续。", "zh-CN", "提示：按任意键继续。")]
    [InlineData("提示：Are you sure you want to exit?", "你确定要退出吗", "zh-CN", "提示：你确定要退出吗？")]
    [InlineData("提示：Are you sure you want to exit?", "你确定要退出吗？", "zh-CN", "提示：你确定要退出吗？")]
    [InlineData("提示：Do not close this window!", "不要关闭此窗口", "zh-CN", "提示：不要关闭此窗口！")]
    [InlineData("提示：Press any key to continue...", "按任意键继续", "zh-CN", "提示：按任意键继续...")]
    public async Task GoogleWeb_SingleClauseWithTrailingPunctuation_SplicesCleanlyInTwoRequests(
        string source, string probeTranslation, string target, string expected)
    {
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            return Json(JsonSerializer.Serialize(texts.Select(t =>
                t == source
                    ? new[] { t, target }
                    : [probeTranslation, "en"])));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([source], target));

        Assert.Equal(expected, answer.Text);
        Assert.Equal("en", answer.DetectedLanguage);
        Assert.False(answer.Untranslated);
        Assert.Equal(2, sent.Count);
    }

    // zh-Hant -> zh-Hans: Google Web converts the Traditional Chinese label to Simplified in
    // RTT #1 while misreporting "en". Because the Han label is already converted, splicing the
    // probe's Simplified translation is provably safe and finishes in 2 RTTs.
    [Fact]
    public async Task GoogleWeb_TraditionalToSimplifiedLabelConvertedWithEnMisreport_ReusesProbeInTwoRequests()
    {
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                Mixed => new[] { "角色名称：艾莉丝 She has been waiting for you since morning.", "en" },
                Clause => ["她从早上就在等你了", "en"],
                _ => [t, "en"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([Mixed], "zh-CN"));

        Assert.Equal("角色名称：艾莉丝 她从早上就在等你了。", answer.Text);
        Assert.Equal("en", answer.DetectedLanguage);
        Assert.False(answer.Untranslated);
        Assert.Equal(2, sent.Count);
    }

    // zh-Hant -> zh-Hans where RTT #1 did NOT convert the Traditional label (left untouched with
    // "en" misreport): direct splice would leave Traditional Han unconverted, so step 3 MUST run.
    [Fact]
    public async Task GoogleWeb_TraditionalToSimplifiedLabelUntouchedWithEnMisreport_FallsBackToThreeRequests()
    {
        const string simplifiedRescued = "角色名称：艾莉丝 她从早上就在等你了。";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return Json(JsonSerializer.Serialize(texts.Select(_ => simplifiedRescued)));

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                Clause => new[] { "她从早上就在等你了", "en" },
                _ => [t, "en"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([Mixed], "zh-CN"));

        Assert.Equal(simplifiedRescued, answer.Text);
        Assert.Equal("en", answer.DetectedLanguage);
        Assert.False(answer.Untranslated);
        Assert.Equal(3, sent.Count);
        Assert.Equal("en", sent[2].Source);
        Assert.Equal(new[] { Mixed }, sent[2].Texts);
    }

    [Fact]
    public async Task GoogleWeb_SimplifiedToTraditionalUntouched_FallsBackToThreeRequests()
    {
        const string source = "角色名称：艾莉丝 She has been waiting for you since morning.";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return Json(JsonSerializer.Serialize(texts.Select(_ => Rescued)));

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                Clause => new[] { "她從早上就在等你了", "en" },
                _ => [t, "zh-CN"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([source], "zh-TW"));

        Assert.Equal(Rescued, answer.Text);
        Assert.Equal(3, sent.Count);
        Assert.Equal("en", sent[2].Source);
    }

    [Fact]
    public async Task GoogleWeb_MultiClauseMixedText_FallsBackToThreeRequests()
    {
        const string source = "提示：Press any key to continue，然後 Click the start button now";
        const string fullRescued = "提示：按任意键继续，然后立即点击开始按钮";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return Json(JsonSerializer.Serialize(texts.Select(_ => fullRescued)));

            return Json(JsonSerializer.Serialize(texts.Select(t =>
                t == source
                    ? new[] { t, "zh-CN" }
                    : ["按任意键继续", "en"])));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([source], "zh-CN"));

        Assert.Equal(fullRescued, answer.Text);
        Assert.Equal(3, sent.Count);
        Assert.Equal("en", sent[2].Source);
        Assert.Equal(new[] { source }, sent[2].Texts);
    }

    [Theory]
    [InlineData("キャラ名：アリス She has been waiting.", "zh-TW", "角色名：愛麗絲 她一直在等。")]
    [InlineData("캐릭터：앨리스 She has been waiting.", "zh-CN", "角色：爱丽丝 她一直在等。")]
    [InlineData("提示：Привет She has been waiting.", "zh-CN", "提示：你好 她一直在等。")]
    public async Task GoogleWeb_KanaOrHangulPlusEnglishToChinese_FallsBackToThreeRequests(
        string source, string target, string fullRescued)
    {
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return Json(JsonSerializer.Serialize(texts.Select(_ => fullRescued)));

            return Json(JsonSerializer.Serialize(texts.Select(t =>
                t == source
                    ? new[] { t, target }
                    : ["她一直在等", "en"])));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([source], target));

        Assert.Equal(fullRescued, answer.Text);
        Assert.Equal(3, sent.Count);
        Assert.Equal("en", sent[2].Source);
        Assert.Equal(new[] { source }, sent[2].Texts);
    }

    [Fact]
    public async Task GoogleWeb_AmbiguousRepeatedClause_FallsBackToThreeRequests()
    {
        const string source = "提示：Press any key to continue — Press any key to continue";
        const string fullRescued = "提示：按任意键继续 — 按任意键继续";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return Json(JsonSerializer.Serialize(texts.Select(_ => fullRescued)));

            return Json(JsonSerializer.Serialize(texts.Select(t =>
                t == source
                    ? new[] { t, "zh-CN" }
                    : ["按任意键继续", "en"])));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([source], "zh-CN"));

        Assert.Equal(fullRescued, answer.Text);
        Assert.Equal(3, sent.Count);
        Assert.Equal("en", sent[2].Source);
    }

    [Fact]
    public async Task GoogleWeb_UnchangedProbeTranslation_FallsBackToThreeRequests()
    {
        const string source = "提示：Press any key to continue";
        const string fullRescued = "提示：按任意键继续";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return Json(JsonSerializer.Serialize(texts.Select(_ => fullRescued)));

            return Json(JsonSerializer.Serialize(texts.Select(t =>
                t == source
                    ? new[] { t, "zh-CN" }
                    : [t, "en"])));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([source], "zh-CN"));

        Assert.Equal(fullRescued, answer.Text);
        Assert.Equal(3, sent.Count);
        Assert.Equal("en", sent[2].Source);
    }

    [Fact]
    public async Task GoogleWeb_MixedBatchOfSafeAndUnsafeSuspects_SplicesSafeAndOnlyResendsUnsafe()
    {
        const string safe = "提示：Press any key to continue";
        const string unsafeMulti = "注意：Open the main menu，然后 Click the start button now";
        const string unsafeRescued = "注意：打开主菜单，然后立即点击开始按钮";
        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));

            if (sl != "auto")
                return Json(JsonSerializer.Serialize(texts.Select(_ => unsafeRescued)));

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                "Press any key to continue" => new[] { "按任意键继续", "en" },
                "Click the start button now" => ["立即点击开始按钮", "en"],
                _ => [t, "zh-CN"],
            })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync([safe, unsafeMulti], "zh-CN");

        Assert.Equal(["提示：按任意键继续", unsafeRescued], answers.Select(a => a.Text));
        Assert.All(answers, a => Assert.False(a.Untranslated));
        Assert.Equal(3, sent.Count);
        Assert.Equal("en", sent[2].Source);
        Assert.Equal(new[] { unsafeMulti }, sent[2].Texts);
    }

    [Theory]
    [InlineData("請參閱 https://docs.microsoft.com/en-us/dotnet/core/introduction 文件")]
    [InlineData("連結：http://example.com/a/b https://example.com/c/d www.example.com/e/f")]
    [InlineData("參考：www.github.com/Hon-Lu/OverTranslate 或 www.google.com/about")]
    [InlineData(@"路徑：C:\Users\Sen\Documents\GitHub\OverTranslate\src\Program.cs")]
    [InlineData(@"路徑：C:\Program Files (x86)\Common Files\Microsoft Shared\app.exe")]
    [InlineData("路徑：C:/Program Files/Common Files/Microsoft Shared/app.exe")]
    [InlineData(@"共用：\\fileserver\shared\My Saved Documents\readme.txt")]
    [InlineData("路徑：/usr/local/bin/overtranslate /var/log/app/error.log /etc/hosts")]
    [InlineData("路徑：~/Documents/projects/overtranslate ./src/main.cs ../lib/util.cs")]
    [InlineData("選項：--enable-feature --max-retries --output-dir")]
    [InlineData("用法：tool --verbose --dry-run --config=app.json")]
    [InlineData("變數：camelCaseIdentifier, snake_case_identifier, PascalCaseIdentifier")]
    [InlineData("方法：BatchTranslator.TranslateAsync, MixedScriptText.LatinClause, GoogleWebTranslator.SendAsync")]
    [InlineData("設定：set my_var_name to default_value_here")]
    [InlineData("錯誤：NullReferenceException in BatchTranslator.TranslateAsync")]
    public void LatinClause_ExcludesNonProseTechnicalTokens(string text)
    {
        Assert.Null(MixedScriptText.LatinClause(text));
    }

    [Theory]
    [InlineData("提示：Connect your GitHub account to enable sync.", "Connect your GitHub account to enable sync")]
    [InlineData("提示：Please update your iPhone settings before continuing.", "Please update your iPhone settings before continuing")]
    [InlineData("提示：Visit https://example.com/docs to read the full guide.", "to read the full guide")]
    [InlineData(@"路徑：C:\Users\Alice\file.txt She has been waiting for you since morning.", "She has been waiting for you since morning")]
    public void LatinClause_StillDetectsRealProseBesideTechnicalTokensOrBrandNames(string text, string expected)
    {
        Assert.Equal(expected, MixedScriptText.LatinClause(text));
    }

    [Fact]
    public async Task GoogleWeb_TechnicalTokensBesideCjk_DoNotTriggerFalsePositiveRescue()
    {
        string[] inputs =
        [
            "連結：https://a.example.com/docs https://b.example.com/api www.c.example.com/ref",
            @"路徑：C:\Program Files (x86)\Common Files\Microsoft Shared\app.exe",
            "路徑：/usr/local/bin/overtranslate /var/log/app/error.log /etc/hosts",
            "選項：--enable-feature --max-retries --output-dir",
            "變數：camelCaseIdentifier, snake_case_identifier, PascalCaseIdentifier",
        ];

        var sent = new List<(string Source, string[] Texts)>();
        var handler = new Handler(request =>
        {
            var (sl, texts) = ParseWebRequest(request);
            lock (sent) sent.Add((sl, texts));
            return Json(JsonSerializer.Serialize(texts.Select(t => new[] { t, "zh-TW" })));
        });
        var engine = new GoogleWebTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(inputs, "zh-TW");

        Assert.Single(sent);
        Assert.Equal(inputs, answers.Select(a => a.Text));
        Assert.All(answers, a => Assert.False(a.Untranslated));
    }

    // ---- Google (RPC) --------------------------------------------------------------------

    // RPC reports the text as zh-TW, which matches the target: with a single Latin clause,
    // reusing the probe's translation produces the exact result in 2 RTTs without re-sending Mixed.
    [Fact]
    public async Task GoogleRpc_AMixedTextLeftAsItWas_ReusesProbeWhenTargetMatches()
    {
        var sent = new List<(string Source, string Text)>();
        var handler = new Handler(request =>
        {
            var calls = RpcCalls(request.Body);
            lock (sent) sent.AddRange(calls.Select(c => (c.Source, c.Text)));

            return Text(")]}'\n\n" + JsonSerializer.Serialize(calls.Select((call, i) => new object?[]
            {
                "wrb.fr", "MkEWBc",
                call switch
                {
                    { Source: "en" } => RpcData(Rescued, "en"),
                    { Text: Clause } => RpcData("她從早上就在等你了", "en"),
                    _ => RpcData(call.Text == "Hello" ? "你好" : call.Text, "zh-TW"),
                },
                null, null, null, (i + 1).ToString(),
            })));
        });
        var engine = new GoogleRpcTranslator(new HttpClient(handler));

        var answers = await engine.TranslateAsync(["Hello", Mixed], "zh-TW");

        Assert.Equal(["你好", Rescued], answers.Select(a => a.Text));
        Assert.Equal("en", answers[1].DetectedLanguage);
        Assert.All(answers, a => Assert.False(a.Untranslated));
        Assert.Equal([("auto", "Hello"), ("auto", Mixed), ("auto", Clause)], sent);
    }

    [Fact]
    public async Task GoogleRpc_AMultiClauseMixedText_StillFallsBackToThirdRequest()
    {
        const string multi = "角色名稱：艾莉絲 She has been waiting for you，而且 Please hurry up right now.";
        const string multiClause = "She has been waiting for you";
        const string rescued = "角色名稱：艾莉絲 她一直在等你，而且請現在趕快過來。";
        var sent = new List<(string Source, string Text)>();
        var handler = new Handler(request =>
        {
            var calls = RpcCalls(request.Body);
            lock (sent) sent.AddRange(calls.Select(c => (c.Source, c.Text)));

            return Text(")]}'\n\n" + JsonSerializer.Serialize(calls.Select((call, i) => new object?[]
            {
                "wrb.fr", "MkEWBc",
                call switch
                {
                    { Source: "en" } => RpcData(rescued, "en"),
                    { Text: multiClause } => RpcData("她一直在等你", "en"),
                    _ => RpcData(call.Text, "zh-TW"),
                },
                null, null, null, (i + 1).ToString(),
            })));
        });
        var engine = new GoogleRpcTranslator(new HttpClient(handler));

        var answer = Assert.Single(await engine.TranslateAsync([multi], "zh-TW"));

        Assert.Equal(rescued, answer.Text);
        Assert.Equal("en", answer.DetectedLanguage);
        Assert.Equal([("auto", multi), ("auto", multiClause), ("en", multi)], sent);
    }

    // ---- Helpers -------------------------------------------------------------------------

    /// <summary>
    /// Google (Web) as measured: the mixed text comes back as it was with sl=auto, the sentence on its
    /// own is detected as <paramref name="probeLanguage"/>, and with a language given the text is translated.
    /// </summary>
    private sealed class Web(string probeLanguage, bool failGivenSource = false, string rescueAnswer = Rescued)
        : HttpMessageHandler
    {
        private readonly List<(string Source, string[] Texts)> _sent = [];

        public IReadOnlyList<(string Source, string[] Texts)> Sent { get { lock (_sent) return [.. _sent]; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            var source = uri.Split("sl=")[1].Split('&')[0];
            var texts = (await request.Content!.ReadAsStringAsync(cancellationToken))
                .Split('&').Select(field => Uri.UnescapeDataString(field["q=".Length..].Replace('+', ' '))).ToArray();
            lock (_sent) _sent.Add((source, texts));

            if (source != "auto")
            {
                return failGivenSource
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    : Json(JsonSerializer.Serialize(texts.Select(t => t == Mixed ? rescueAnswer : t)));
            }

            return Json(JsonSerializer.Serialize(texts.Select(t => t switch
            {
                "Hello" => new[] { "你好", "en" },
                Clause => ["她從早上就在等你了", probeLanguage],
                _ => [t, "en"],
            })));
        }
    }

    private sealed class Handler(Func<(string Uri, string Body), HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
    }

    private sealed class AsyncHandler(Func<(string Uri, string Body), Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            await answer((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
    }

    /// <summary>The text and source language of each call in a batchexecute envelope.</summary>
    private static List<(string Text, string Source)> RpcCalls(string body)
    {
        var request = Uri.UnescapeDataString(body["f.req=".Length..].Replace('+', ' '));
        using var envelope = JsonDocument.Parse(request);
        return envelope.RootElement[0].EnumerateArray().Select(call =>
        {
            using var inner = JsonDocument.Parse(call[1].GetString()!);
            var args = inner.RootElement[0];
            return (args[0].GetString()!, args[1].GetString()!);
        }).ToList();
    }

    private static string RpcData(string translation, string detected) => JsonSerializer.Serialize(new object?[]
    {
        null,
        new object?[]
        {
            new object?[] { new object?[] { translation } },
            "zh-TW", 1, detected,
        },
    });

    private static (string Source, string[] Texts) ParseWebRequest((string Uri, string Body) request) =>
    (
        request.Uri.Split("sl=")[1].Split('&')[0],
        request.Body.Split('&').Select(field => Uri.UnescapeDataString(field["q=".Length..].Replace('+', ' '))).ToArray()
    );

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };
}
