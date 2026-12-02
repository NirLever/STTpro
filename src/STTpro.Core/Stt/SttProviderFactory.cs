using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using STTpro.Core.Logging;
using STTpro.Core.Security;
using STTpro.Core.Settings;

namespace STTpro.Core.Stt;

public class SttProviderFactory
{
    private const string FallbackModel = "large-v3";
    private const string NoKey = "";

    private readonly DpapiCredentialStore _credentialStore;
    private readonly ISettingsService _settings;
    private readonly LocalWhisperServer _localWhisper;

    // Cache HttpClient per endpoint and key to reuse TCP connections. The key is part of the
    // cache key so a changed API key takes effect immediately.
    private readonly ConcurrentDictionary<string, HttpClient> _httpClientCache = new();

    // Per endpoint: fingerprint of the API key it refused. Local Whisper is used until the key differs.
    private readonly ConcurrentDictionary<string, string> _rejectedKeys = new();

    private long _lastPrewarmTicks;

    /// <summary>Raised once when an API key is found unusable and local Whisper takes over.</summary>
    public event Action<string>? LocalFallbackStarted;

    public SttProviderFactory(DpapiCredentialStore credentialStore, ISettingsService settings, LocalWhisperServer localWhisper)
    {
        _credentialStore = credentialStore;
        _settings = settings;
        _localWhisper = localWhisper;
    }

    /// <summary>Provider that transcribes right now: the configured one, or "local" while falling back.</summary>
    public string ActiveProviderType
    {
        get
        {
            var config = _settings.Current.SttProvider;
            if (!ApiProviders.RequiresApiKey(config.ProviderType) || !LocalAvailable) return config.ProviderType;
            return IsRejected(Endpoint(config), Fingerprint(LoadKey(config))) ? "local" : config.ProviderType;
        }
    }

    /// <summary>True if local Whisper is the active provider or is covering for a lost connection.</summary>
    public bool IsLocalInUse => _localWhisper.IsBusy || ActiveProviderType == "local";

    /// <summary>
    /// Create an STT provider using the current settings configuration.
    /// </summary>
    public ISttProvider Create()
    {
        var config = _settings.Current.SttProvider;
        return CreateFromConfig(config);
    }

    /// <summary>
    /// Create an STT provider from explicit config (used for chunk transcription
    /// where config is captured at recording start).
    /// </summary>
    public ISttProvider CreateFromConfig(ApiProviderConfig config)
    {
        if (UsesBundledServer(config))
            return CreateLocal(config.Model);

        var baseUrl = ApiProviders.GetEffectiveBaseUrl(config, isStt: true);
        if (!ApiProviders.RequiresApiKey(config.ProviderType))
            return new WhisperApiProvider(GetClient(baseUrl, null), config.Model, baseUrl, SttRetryPolicy.Single);

        var apiKey = LoadKey(config);
        WhisperApiProvider Cloud() =>
            new(GetClient(baseUrl, apiKey), config.Model, baseUrl, CloudPolicy);

        // Without local Whisper there is nothing to fall back to: use the cloud as configured.
        if (!LocalAvailable)
            return apiKey != null
                ? Cloud()
                : throw new InvalidOperationException(
                    $"No API key configured for {config.ProviderType}. Please set your API key in Settings.");

        var endpoint = Endpoint(config);
        var fingerprint = Fingerprint(apiKey);
        if (apiKey == null)
            MarkRejected(endpoint, fingerprint, $"No API key configured for {config.ProviderType}.");
        if (IsRejected(endpoint, fingerprint))
            return CreateLocal(FallbackModel);

        return new FallbackSttProvider(
            Cloud(),
            () => CreateLocal(FallbackModel),
            reason => MarkRejected(endpoint, fingerprint, reason));
    }

    /// <summary>
    /// Gets ready to transcribe while the user is still speaking: opens the connection to the cloud
    /// API (so the upload does not wait for DNS and TLS), or loads the local model.
    /// </summary>
    public void WarmUp() => _ = Task.Run(async () =>
    {
        try
        {
            var config = _settings.Current.SttProvider;
            if (UsesBundledServer(config))
                await _localWhisper.WarmUpAsync(config.Model).ConfigureAwait(false);
            else if (ActiveProviderType == "local")
                await _localWhisper.WarmUpAsync(FallbackModel).ConfigureAwait(false);
            else if (ApiProviders.RequiresApiKey(config.ProviderType) && LoadKey(config) is { } key)
                await PrewarmConnectionAsync(ApiProviders.GetEffectiveBaseUrl(config, isStt: true), key).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FileLogger.Info($"Warm-up skipped: {ex.Message}");
        }
    });

    private async Task PrewarmConnectionAsync(string baseUrl, string apiKey)
    {
        // An open connection stays usable for PooledConnectionIdleTimeout; don't reopen it per recording.
        long now = DateTime.UtcNow.Ticks;
        if (now - Interlocked.Read(ref _lastPrewarmTicks) < TimeSpan.FromSeconds(20).Ticks) return;
        Interlocked.Exchange(ref _lastPrewarmTicks, now);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var request = new HttpRequestMessage(HttpMethod.Head, baseUrl.TrimEnd('/') + "/models");
        try
        {
            using var response = await GetClient(baseUrl, apiKey).SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            Interlocked.Exchange(ref _lastPrewarmTicks, 0);
            FileLogger.Info($"Could not open a connection ahead of time ({ex.Message}); the upload will retry.");
        }
    }

    /// <summary>Whether local Whisper can take over when the cloud is unusable.</summary>
    protected virtual bool LocalAvailable => _localWhisper.IsInstalled;

    protected virtual SttRetryPolicy CloudPolicy => SttRetryPolicy.Cloud;

    protected virtual ISttProvider CreateLocal(string model)
    {
        var baseUrl = ApiProviders.GetDefaultBaseUrl("local", isStt: true)!;
        return new LocalWhisperProvider(_localWhisper,
            new WhisperApiProvider(GetClient(baseUrl, null), model, baseUrl, SttRetryPolicy.Single));
    }

    // With a custom base URL the user runs their own server, so there is nothing to start.
    private static bool UsesBundledServer(ApiProviderConfig config) =>
        config.ProviderType == "local" && string.IsNullOrEmpty(config.BaseUrl);

    private HttpClient GetClient(string baseUrl, string? apiKey) =>
        _httpClientCache.GetOrAdd($"{baseUrl}|{Fingerprint(apiKey)}", _ =>
        {
            var handler = new SocketsHttpHandler
            {
                // A dead network should fail in seconds, not hang: the retry policy then tries again.
                ConnectTimeout = TimeSpan.FromSeconds(5),
                // Routers silently drop idle connections; reusing one of those fails mid-upload.
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            };
            // Cloud requests are timed per attempt by SttRetryPolicy. Without a key this is a local
            // server, which on the CPU can be slow.
            var client = new HttpClient(handler)
            {
                Timeout = apiKey == null ? TimeSpan.FromSeconds(240) : Timeout.InfiniteTimeSpan
            };
            if (apiKey != null)
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return client;
        });

    private string? LoadKey(ApiProviderConfig config)
    {
        var key = _credentialStore.LoadApiKey(config.ApiKeySlot);
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }

    private static string Endpoint(ApiProviderConfig config) =>
        $"{config.ApiKeySlot}|{ApiProviders.GetEffectiveBaseUrl(config, isStt: true)}";

    private static string Fingerprint(string? apiKey) =>
        apiKey == null ? NoKey : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));

    private bool IsRejected(string endpoint, string fingerprint) =>
        _rejectedKeys.TryGetValue(endpoint, out var rejected) && rejected == fingerprint;

    private void MarkRejected(string endpoint, string fingerprint, string reason)
    {
        lock (_rejectedKeys)
        {
            if (IsRejected(endpoint, fingerprint)) return;
            _rejectedKeys[endpoint] = fingerprint;
        }
        LocalFallbackStarted?.Invoke(reason);
    }
}
