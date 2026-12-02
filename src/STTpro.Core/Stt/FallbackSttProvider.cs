using System.Net;
using STTpro.Core.Logging;

namespace STTpro.Core.Stt;

/// <summary>The provider refused the API key itself (invalid, or out of credits), so retrying cannot help.</summary>
public sealed class ApiKeyRejectedException : HttpRequestException
{
    public ApiKeyRejectedException(string message, HttpStatusCode status) : base(message, null, status) { }
}

/// <summary>
/// Uses the cloud provider, and transcribes the same audio locally if it refuses the API key or
/// cannot be reached. Only a refused key is remembered; a lost connection affects one recording.
/// </summary>
public sealed class FallbackSttProvider : ISttProvider
{
    private readonly ISttProvider _cloud;
    private readonly Func<ISttProvider> _createLocal;
    private readonly Action<string> _onKeyRejected;

    public FallbackSttProvider(ISttProvider cloud, Func<ISttProvider> createLocal, Action<string> onKeyRejected)
    {
        _cloud = cloud;
        _createLocal = createLocal;
        _onKeyRejected = onKeyRejected;
    }

    public string DisplayName => _cloud.DisplayName;

    public async Task<SttResult> TranscribeAsync(
        Stream audioStream, string? languageHint = null, CancellationToken ct = default)
    {
        // Sending a request closes the stream it is given, so keep the audio for the second attempt.
        using var buffer = new MemoryStream();
        await audioStream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var audio = buffer.ToArray();

        try
        {
            return await _cloud.TranscribeAsync(new MemoryStream(audio), languageHint, ct).ConfigureAwait(false);
        }
        catch (ApiKeyRejectedException ex)
        {
            FileLogger.Info($"API key rejected ({ex.Message}) — transcribing locally.");
            _onKeyRejected(ex.Message);
            return await TranscribeLocallyAsync(audio, languageHint, ex, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsConnectionFailure(ex) && !ct.IsCancellationRequested)
        {
            FileLogger.Info($"Cloud transcription unreachable ({ex.Message}) — transcribing this recording locally.");
            return await TranscribeLocallyAsync(audio, languageHint, ex, ct).ConfigureAwait(false);
        }
    }

    // No status code means no answer arrived: dropped connection, no network, or a timeout.
    private static bool IsConnectionFailure(Exception ex) =>
        ex is HttpRequestException { StatusCode: null } or TaskCanceledException;

    private async Task<SttResult> TranscribeLocallyAsync(
        byte[] audio, string? languageHint, Exception cause, CancellationToken ct)
    {
        try
        {
            return await _createLocal().TranscribeAsync(new MemoryStream(audio), languageHint, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{cause.Message} Local Whisper also failed: {ex.Message}", ex);
        }
    }
}
