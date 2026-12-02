using System.Diagnostics;
using System.Text;
using System.Text.Json;
using STTpro.Core.Logging;
using STTpro.Core.Settings;

namespace STTpro.Core.Stt;

/// <summary>
/// Runs local-whisper/server.py (faster-whisper) as a child process. The child exits when
/// this process does, so it cannot outlive STTpro even if STTpro crashes.
/// </summary>
public sealed class LocalWhisperServer : IDisposable
{
    public const int Port = 8917;
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    private readonly ISettingsService _settings;
    private readonly HttpClient _http = new()
    {
        BaseAddress = new Uri($"http://127.0.0.1:{Port}"),
        Timeout = TimeSpan.FromSeconds(2)
    };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private volatile bool _disposed;
    private int _activeRequests;

    /// <summary>Whether the Python environment for local Whisper exists.</summary>
    public bool IsInstalled
    {
        get
        {
            try { PythonPath(); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }

    /// <summary>True while a recording is being transcribed locally.</summary>
    public bool IsBusy => Volatile.Read(ref _activeRequests) > 0;

    internal void RequestStarted() => Interlocked.Increment(ref _activeRequests);
    internal void RequestFinished() => Interlocked.Decrement(ref _activeRequests);

    public LocalWhisperServer(ISettingsService settings)
    {
        _settings = settings;
    }

    /// <summary>Starts the server if needed and waits until it accepts requests.</summary>
    public async Task EnsureReadyAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is { HasExited: false }) return;

            _process?.Dispose();
            _process = null;
            _process = Start(PythonPath());

            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < StartTimeout)
            {
                if (_process.HasExited)
                    throw new InvalidOperationException(
                        $"Local Whisper stopped while starting (exit code {_process.ExitCode}). See sttpro.log.");
                if (await IsHealthyAsync(ct).ConfigureAwait(false)) return;
                await Task.Delay(100, ct).ConfigureAwait(false);
            }

            Kill();
            throw new TimeoutException("Local Whisper did not start in time. See sttpro.log.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads the model in the background so it is ready when the recording ends.</summary>
    public async Task WarmUpAsync(string model)
    {
        try
        {
            await EnsureReadyAsync().ConfigureAwait(false);
            using var content = new StringContent(
                JsonSerializer.Serialize(new { model }), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync("/warm", content).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FileLogger.Error("Local Whisper warm-up failed", ex);
        }
    }

    /// <summary>The configured Python, or the environment created from local-whisper/requirements.txt.</summary>
    private string PythonPath()
    {
        var configured = _settings.Current.LocalWhisperPython;
        var path = !string.IsNullOrWhiteSpace(configured)
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "STTpro", "whisper-venv", "Scripts", "python.exe");
        if (!File.Exists(path))
            throw new InvalidOperationException($"Local Whisper is not installed: {path} was not found.");
        return path;
    }

    private async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync("/health", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }

    private static Process Start(string python)
    {
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var script = Path.Combine(AppContext.BaseDirectory, "local-whisper", "server.py");
        foreach (var arg in new[] { "-I", "-u", script, "--port", Port.ToString(),
                                    "--parent", Environment.ProcessId.ToString() })
            info.ArgumentList.Add(arg);

        var process = new Process { StartInfo = info };
        process.OutputDataReceived += LogLine;
        process.ErrorDataReceived += LogLine;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        FileLogger.Info($"Local Whisper starting (pid {process.Id})");
        return process;
    }

    private static void LogLine(object sender, DataReceivedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.Data))
            FileLogger.Info($"[local-whisper] {e.Data}");
    }

    private void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }
        _process?.Dispose();
        _process = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Kill();
        _http.Dispose();
    }
}

/// <summary>Transcribes with the bundled local server, starting it on demand.</summary>
public sealed class LocalWhisperProvider : ISttProvider
{
    private readonly LocalWhisperServer _server;
    private readonly ISttProvider _inner;

    public LocalWhisperProvider(LocalWhisperServer server, ISttProvider inner)
    {
        _server = server;
        _inner = inner;
    }

    public string DisplayName => "Local Whisper";

    public async Task<SttResult> TranscribeAsync(
        Stream audioStream, string? languageHint = null, CancellationToken ct = default)
    {
        _server.RequestStarted();
        try
        {
            await _server.EnsureReadyAsync(ct).ConfigureAwait(false);
            return await _inner.TranscribeAsync(audioStream, languageHint, ct).ConfigureAwait(false);
        }
        finally
        {
            _server.RequestFinished();
        }
    }
}
