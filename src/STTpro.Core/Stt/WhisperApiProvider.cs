using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using STTpro.Core.Logging;

namespace STTpro.Core.Stt;

public class WhisperApiProvider : ISttProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly string _model;
    private readonly string _baseUrl;
    private readonly SttRetryPolicy _policy;

    public string DisplayName => "OpenAI-compatible Whisper";

    public WhisperApiProvider(HttpClient httpClient, string model = "whisper-1", string baseUrl = "https://api.openai.com/v1",
        SttRetryPolicy? policy = null)
    {
        _policy = policy ?? SttRetryPolicy.Single;
        _httpClient = httpClient;
        _model = model;
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public async Task<SttResult> TranscribeAsync(
        Stream audioStream,
        string? languageHint = null,
        CancellationToken ct = default)
    {
        // Read the audio once: every attempt sends its own copy, and the caller's stream is left
        // open so it can be saved if transcription fails.
        byte[] audio;
        if (audioStream is MemoryStream memory)
        {
            audio = memory.ToArray();
        }
        else
        {
            using var copy = new MemoryStream();
            await audioStream.CopyToAsync(copy, ct).ConfigureAwait(false);
            audio = copy.ToArray();
        }

        double seconds = Math.Max(0, (audio.Length - 44) / 32000.0);
        return await _policy.RunAsync((n, token) => SendAsync(audio, languageHint, n, token), seconds, ct)
            .ConfigureAwait(false);
    }

    private async Task<SttResult> SendAsync(byte[] audio, string? languageHint, int attempt, CancellationToken ct)
    {
        using var content = new MultipartFormDataContent();

        var audioContent = new ByteArrayContent(audio);
        audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(audioContent, "file", "audio.wav");
        content.Add(new StringContent(_model), "model");

        if (!string.IsNullOrEmpty(languageHint))
        {
            content.Add(new StringContent(languageHint), "language");
        }

        // Request verbose JSON to get language detection, duration, and no_speech_prob
        content.Add(new StringContent("verbose_json"), "response_format");

        var endpoint = $"{_baseUrl}/audio/transcriptions";
        FileLogger.Info($"Calling Whisper API: endpoint={endpoint}, model={_model}, language={languageHint ?? "auto"}, attempt={attempt}");

        using var response = await _httpClient.PostAsync(endpoint, content, ct).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        FileLogger.Info($"Whisper API response status: {response.StatusCode} (attempt {attempt})");
        FileLogger.Info($"Whisper API response body: {json}");

        if (!response.IsSuccessStatusCode)
        {
            var (message, code) = ReadError(json);
            message ??= $"The server returned {(int)response.StatusCode} ({response.ReasonPhrase}).";
            if (IsKeyRejected((int)response.StatusCode, code))
                throw new ApiKeyRejectedException(message, response.StatusCode);
            throw new HttpRequestException(message, null, response.StatusCode);
        }

        var result = JsonSerializer.Deserialize<WhisperResponse>(json, JsonOptions);

        // Compute duration-weighted average no_speech_prob across segments.
        // Using Max caused valid long chunks to be rejected when a short
        // trailing segment had high silence probability. Using Min would be
        // too permissive on hallucinations. Weighted-average is the right
        // middle ground: dominated by the bulk of the audio.
        double noSpeechProb = 0;
        if (result?.Segments is { Count: > 0 } segs)
        {
            double totalDuration = 0;
            double weightedSum = 0;
            foreach (var s in segs)
            {
                double dur = Math.Max(s.End - s.Start, 0.1); // avoid zero-weight
                weightedSum += s.NoSpeechProb * dur;
                totalDuration += dur;
            }
            noSpeechProb = totalDuration > 0 ? weightedSum / totalDuration : segs.Max(s => s.NoSpeechProb);
        }

        FileLogger.Info($"Whisper: no_speech_prob={noSpeechProb:F3}, duration={result?.Duration:F1}s");

        return new SttResult(
            Text: result?.Text?.Trim() ?? "",
            DetectedLanguage: result?.Language ?? "unknown",
            Duration: TimeSpan.FromSeconds(result?.Duration ?? 0),
            Confidence: 1.0,
            NoSpeechProbability: noSpeechProb);
    }

    // 429 also means "too many requests right now", which passes; only an exhausted quota is about the key.
    private static bool IsKeyRejected(int status, string? code) =>
        status is 401 or 402 or 403 ||
        (status == 429 && code is "insufficient_quota" or "credit_balance_exhausted");

    private static (string? Message, string? Code) ReadError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var error = doc.RootElement.GetProperty("error");
            string? Get(string name) =>
                error.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var code = Get("type") == "insufficient_quota" ? "insufficient_quota" : Get("code");
            return (Get("message"), code);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return (null, null);
        }
    }

    private class WhisperResponse
    {
        public string? Text { get; set; }
        public string? Language { get; set; }
        public double? Duration { get; set; }
        public List<WhisperSegment>? Segments { get; set; }
    }

    private class WhisperSegment
    {
        [JsonPropertyName("no_speech_prob")]
        public double NoSpeechProb { get; set; }

        [JsonPropertyName("start")]
        public double Start { get; set; }

        [JsonPropertyName("end")]
        public double End { get; set; }
    }
}
