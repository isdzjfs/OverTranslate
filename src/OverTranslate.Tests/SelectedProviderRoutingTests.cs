using System.Net;
using System.Net.Http;
using System.Windows;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.LocalAi;
using OverTranslate.Services.Providers;
using OverTranslate.Translation;
using Xunit;

namespace OverTranslate.Tests;

public class SelectedProviderRoutingTests
{
    [Theory]
    [InlineData(TranslationProvider.Google, "/translate_a/t")]
    [InlineData(TranslationProvider.Google2, "/translate_a/t")]
    [InlineData(TranslationProvider.GoogleChrome, "/v1/translateHtml")]
    [InlineData(TranslationProvider.Bing, "/translator")]
    [InlineData(TranslationProvider.Microsoft, "/translate")]
    [InlineData(TranslationProvider.Youdao, "/")]
    [InlineData(TranslationProvider.TranSmart, "/api/imt")]
    [InlineData(TranslationProvider.Yandex, "/api/v1/tr.json/translate")]
    [InlineData(TranslationProvider.DeepL, "/v2/translate")]
    public async Task HttpFailure_UsesOnlyTheSelectedEndpointOnce(TranslationProvider provider, string path)
    {
        using var handler = new RejectingHandler();
        using var http = new HttpClient(handler);
        var service = new TranslationService(
            http,
            loadGoogleKey: () => "test-key",
            saveGoogleKey: _ => { },
            loadTranSmartHost: () => "",
            saveTranSmartHost: _ => { });

        var error = await Assert.ThrowsAsync<TranslationEngineException>(() => service.TranslateAsync(
            [new OcrTextBlock("Hello world", new Rect())], "EN", "ZH-HANS", "test-deepl-key", engine: provider));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(path, Assert.Single(handler.Requests).AbsolutePath);
    }

    [Fact]
    public async Task OpenAi_HttpFailure_UsesOnlyTheSelectedEndpointWithoutFallingBack()
    {
        using var handler = new RejectingHandler();
        using var http = new HttpClient(handler);
        var service = new TranslationService(
            http,
            loadTranSmartHost: () => "",
            saveTranSmartHost: _ => { },
            openAiOptions: () => new OpenAiCompatibleOptions("http://127.0.0.1:11434/v1", "test-model"));

        await Assert.ThrowsAsync<HttpRequestException>(() => service.TranslateAsync(
            [new OcrTextBlock("Hello world", new Rect())], "EN", "ZH-HANS", "", engine: TranslationProvider.OpenAI));

        Assert.Equal("/v1/chat/completions", Assert.Single(handler.Requests).AbsolutePath);
    }

    [Fact]
    public async Task LocalAi_BackendFailure_DoesNotFallBackToHttpEngines()
    {
        using var handler = new RejectingHandler();
        using var http = new HttpClient(handler);
        var service = new TranslationService(
            http,
            loadTranSmartHost: () => "",
            saveTranSmartHost: _ => { },
            localAiBackend: new FailingLocalAiBackend(),
            localAiOptions: () => new LocalAiOptions(Batch: false, Style: "", TimeoutSeconds: 10));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TranslateAsync(
            [new OcrTextBlock("Hello world", new Rect())], "EN", "ZH-HANS", "", engine: TranslationProvider.LocalAI));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void EveryProvider_IsRoutedWithoutUnhandledEnumValues()
    {
        using var handler = new RejectingHandler();
        using var http = new HttpClient(handler);
        var service = new TranslationService(
            http,
            loadTranSmartHost: () => "",
            saveTranSmartHost: _ => { },
            localAiBackend: new FailingLocalAiBackend());

        foreach (var provider in Enum.GetValues<TranslationProvider>())
        {
            var requiresKey = service.ProviderRequiresApiKey(provider);
            Assert.Equal(provider == TranslationProvider.DeepL, requiresKey);
        }
    }

    private sealed class FailingLocalAiBackend : ILocalAiBackend
    {
        public Task<LocalAiReady> ReadyAsync(CancellationToken token) =>
            Task.FromException<LocalAiReady>(new InvalidOperationException("local backend unavailable"));
    }

    private sealed class RejectingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        }
    }
}
