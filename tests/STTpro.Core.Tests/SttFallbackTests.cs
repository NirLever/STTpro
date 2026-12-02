using System.Net;
using System.Net.Sockets;
using System.Text;
using STTpro.Core.Security;
using STTpro.Core.Settings;
using STTpro.Core.Stt;

namespace STTpro.Core.Tests;

public sealed class SttFallbackTests : IDisposable
{
    private const string NoCredits =
        """{"error":{"message":"You have no credits remaining.","type":"insufficient_quota","code":"credit_balance_exhausted"}}""";
    private const string RateLimited =
        """{"error":{"message":"Slow down.","type":"requests","code":"rate_limit_exceeded"}}""";
    private const string Ok = """{"text":"from cloud","language":"english","duration":1.0,"segments":[]}""";

    private readonly HttpListener _cloud = new();
    private readonly string _url;
    private readonly Keys _keys = new();
    private readonly Settings _settings = new();
    private readonly LocalWhisperServer _server;
    private readonly Factory _factory;
    private readonly List<string> _notices = new();
    private int _status = 200;
    private string _body = Ok;
    private int _cloudCalls;
    private string? _lastAuth;
    private bool _drop;

    public SttFallbackTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _url = $"http://127.0.0.1:{port}/";
        _cloud.Prefixes.Add(_url);
        _cloud.Start();
        _ = Task.Run(Serve);

        _settings.Current.SttProvider.BaseUrl = _url;
        _server = new LocalWhisperServer(_settings);
        _factory = new Factory(_keys, _settings, _server);
        _factory.LocalFallbackStarted += _notices.Add;
    }

    private async Task Serve()
    {
        try
        {
            while (true)
            {
                var context = await _cloud.GetContextAsync();
                _cloudCalls++;
                _lastAuth = context.Request.Headers["Authorization"];
                await context.Request.InputStream.CopyToAsync(Stream.Null);
                if (_drop) { context.Response.Abort(); continue; }
                context.Response.StatusCode = _status;
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(_body));
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
    }

    private Task<SttResult> Transcribe() =>
        _factory.Create().TranscribeAsync(new MemoryStream(new byte[] { 1, 2, 3 }));

    [Fact]
    public async Task ValidKey_UsesCloud()
    {
        Assert.Equal("from cloud", (await Transcribe()).Text);
        Assert.Equal("openai", _factory.ActiveProviderType);
        Assert.Empty(_notices);
    }

    [Theory]
    [InlineData(429, NoCredits)]
    [InlineData(401, """{"error":{"message":"Incorrect API key provided.","code":"invalid_api_key"}}""")]
    [InlineData(402, "not json")]
    public async Task RejectedKey_TranscribesSameAudioLocally_AndStopsCallingCloud(int status, string body)
    {
        (_status, _body) = (status, body);

        Assert.Equal("local large-v3: 1,2,3", (await Transcribe()).Text);
        Assert.Equal("local large-v3: 1,2,3", (await Transcribe()).Text);

        Assert.Equal(1, _cloudCalls);
        Assert.Single(_notices);
        Assert.Equal("local", _factory.ActiveProviderType);
    }

    [Fact]
    public async Task ChangedKey_GoesBackToCloud_WithTheNewKey()
    {
        (_status, _body) = (429, NoCredits);
        await Transcribe();

        (_status, _body) = (200, Ok);
        _keys.Key = "new-key";

        Assert.Equal("openai", _factory.ActiveProviderType);
        Assert.Equal("from cloud", (await Transcribe()).Text);
        Assert.Equal("Bearer new-key", _lastAuth);
    }

    [Fact]
    public async Task MissingKey_UsesLocal()
    {
        _keys.Key = null;
        Assert.StartsWith("local", (await Transcribe()).Text);
        Assert.Equal(0, _cloudCalls);
        Assert.Single(_notices);
    }

    [Theory]
    [InlineData(429, RateLimited)]
    [InlineData(500, "oops")]
    public async Task TemporaryErrors_DoNotSwitchToLocal(int status, string body)
    {
        (_status, _body) = (status, body);
        await Assert.ThrowsAsync<HttpRequestException>(Transcribe);
        Assert.Equal("openai", _factory.ActiveProviderType);
    }

    [Fact]
    public async Task CloudFailure_LeavesCallersStreamUsableForRetry()
    {
        (_status, _body) = (500, "oops");
        var audio = new MemoryStream(new byte[] { 1, 2, 3 });
        await Assert.ThrowsAsync<HttpRequestException>(() => _factory.Create().TranscribeAsync(audio));

        (_status, _body) = (200, Ok);
        audio.Position = 0;
        Assert.Equal("from cloud", (await _factory.Create().TranscribeAsync(audio)).Text);
    }

    [Fact]
    public async Task LostConnection_UsesLocalForThatRecordingOnly()
    {
        _drop = true;
        Assert.Equal("local large-v3: 1,2,3", (await Transcribe()).Text);
        Assert.Equal("openai", _factory.ActiveProviderType);

        _drop = false;
        Assert.Equal("from cloud", (await Transcribe()).Text);
    }

    [Fact]
    public async Task BothFail_ReportsBothReasons()
    {
        (_status, _body) = (429, NoCredits);
        _factory.LocalFails = true;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(Transcribe);
        Assert.Contains("no credits", ex.Message);
        Assert.Contains("local broke", ex.Message);
    }

    public void Dispose()
    {
        _cloud.Close();
        _server.Dispose();
    }

    private sealed class Keys : DpapiCredentialStore
    {
        public string? Key = "old-key";
        public override string? LoadApiKey(string slot = "default") => Key;
    }

    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public Task LoadAsync() => Task.CompletedTask;
        public Task SaveAsync() => Task.CompletedTask;
        public event EventHandler? SettingsChanged { add { } remove { } }
    }

    private sealed class Factory : SttProviderFactory
    {
        public bool LocalFails;
        public Factory(DpapiCredentialStore k, ISettingsService s, LocalWhisperServer l) : base(k, s, l) { }
        protected override bool LocalAvailable => true;
        protected override SttRetryPolicy CloudPolicy => SttRetryPolicyTests.Fast;
        protected override ISttProvider CreateLocal(string model) => new FakeLocal(model, LocalFails);
    }

    private sealed class FakeLocal(string model, bool fails) : ISttProvider
    {
        public string DisplayName => "fake";

        public async Task<SttResult> TranscribeAsync(Stream audio, string? hint = null, CancellationToken ct = default)
        {
            if (fails) throw new InvalidOperationException("local broke");
            var copy = new MemoryStream();
            await audio.CopyToAsync(copy, ct);
            return new SttResult($"local {model}: {string.Join(",", copy.ToArray())}", "en", TimeSpan.Zero, 1);
        }
    }
}
