using System.Diagnostics;
using System.Net.Http;
using NLog;
using OverTranslate.Models;

namespace OverTranslate.Services;

/// <summary>
/// Prepares Google Translate connections and keeps Google Translate (Beta) warm between captures.
/// Standard Google Translate is warmed only on demand when a capture or translation starts.
/// </summary>
internal sealed class GoogleConnectionKeepAlive(HttpClient http, Func<bool> isActive, TimeProvider? timeProvider = null)
{
    internal GoogleConnectionKeepAlive(HttpClient http, Func<TranslationProvider> selectedProvider, TimeProvider? timeProvider = null)
        : this(http, () => IsWarmable(selectedProvider()), timeProvider)
    {
    }

    internal static bool IsWarmable(TranslationProvider provider) =>
        provider == TranslationProvider.GoogleChrome;

    internal static bool IsWarmable(AppSettings settings) =>
        IsWarmable(settings.Provider) || IsWarmable(settings.Realtime.Provider);

    internal static string? PreconnectEndpointFor(TranslationProvider provider) => provider switch
    {
        TranslationProvider.Google or TranslationProvider.Google2 => StandardEndpoint,
        TranslationProvider.GoogleChrome => Endpoint,
        _ => null,
    };

    // Below SocketsHttpHandler's one-minute idle timeout. A real request also prepares a new
    // connection after the pool's five-minute lifetime or a server-side close, unlike a TCP ping.
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan PreconnectCooldown = TimeSpan.FromSeconds(35);
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);
    internal const string Endpoint = "https://translate-pa.googleapis.com/v1/translateHtml";
    internal const string StandardEndpoint = "https://translate.googleapis.com/translate_a/t";

    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _activityLock = new();
    private readonly Dictionary<string, long> _lastActivity = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);

    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Complete each attempt before starting the delay: a slow/offline connection cannot
            // accumulate overlapping probes, and the first attempt runs at application startup.
            while (!cancellationToken.IsCancellationRequested)
            {
                await TickAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(Interval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal application shutdown, including a probe still in flight.
        }
    }

    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isActive())
            return;

        if (await ProbeAsync(Endpoint, "GoogleChrome", cancellationToken).ConfigureAwait(false))
            RecordEndpointActivity(Endpoint);
    }

    /// <summary>
    /// Preconnects the selected Google translation host on demand when it has been idle longer
    /// than <see cref="PreconnectCooldown"/>. Does nothing for non-Google providers or when a
    /// connection was recently used or is already being warmed.
    /// </summary>
    internal async Task PreconnectAsync(TranslationProvider provider, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = PreconnectEndpointFor(provider);
        if (endpoint is null)
            return;

        var now = _clock.GetTimestamp();
        lock (_activityLock)
        {
            if (_inFlight.Contains(endpoint))
                return;
            if (_lastActivity.TryGetValue(endpoint, out var last) &&
                _clock.GetElapsedTime(last, now) < PreconnectCooldown)
                return;

            _inFlight.Add(endpoint);
        }

        var succeeded = false;
        try
        {
            succeeded = await ProbeAsync(endpoint, provider.ToString(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_activityLock)
            {
                _inFlight.Remove(endpoint);
                // Record attempt time even on best-effort failure so an offline host is not probed
                // on every capture retry, while preserving immediate user-triggered translations.
                if (succeeded || !cancellationToken.IsCancellationRequested)
                    _lastActivity[endpoint] = _clock.GetTimestamp();
            }
        }
    }

    internal void RecordActivity(TranslationProvider provider)
    {
        if (PreconnectEndpointFor(provider) is { } endpoint)
            RecordEndpointActivity(endpoint);
    }

    private void RecordEndpointActivity(string endpoint)
    {
        lock (_activityLock)
            _lastActivity[endpoint] = _clock.GetTimestamp();
    }

    private async Task<bool> ProbeAsync(string endpoint, string label, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var started = Stopwatch.GetTimestamp();

        try
        {
            // HEAD returns 404 (Beta) or 400 (Standard) because these endpoints accept POST.
            // Their headers still establish the same TLS/HTTP connection as translation, without
            // sending a key, query, screenshot, or text.
            using var request = new HttpRequestMessage(HttpMethod.Head, endpoint);
            using var response = await http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            Log.Debug("{Label} connection warmup: HTTP {Status}, {Elapsed} ms",
                label, (int)response.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
                cancellationToken.ThrowIfCancellationRequested();

            // A warmup/preconnect probe is best effort. Offline/timeout failures neither affect a
            // real translation nor cause immediate retries or a switch to another provider.
            Log.Debug("{Label} connection warmup failed: {Reason}", label, ex.GetType().Name);
            return false;
        }
    }
}
