using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Benson.Core.Networking;

/// <summary>
/// AssemblyAI STT 3.7 Realtime Agent over <c>wss://streaming.assemblyai.com/v3/ws</c>.
/// Open only while Push-to-Talk is held; send <c>ForceEndpoint</c> / <c>Terminate</c> and close on release.
/// </summary>
public sealed class AssemblyAiRealtimeClient : IAsyncDisposable
{
    public const string DefaultEndpoint = "wss://streaming.assemblyai.com/v3/ws";
    public const string SpeechModel = "assemblyai-stt-3-7-realtime-agent";
    public const int DefaultSampleRate = 16_000;

    /// <summary>~50 ms of 16-bit mono PCM at 16 kHz.</summary>
    public const int RecommendedChunkSamples = 800;

    private readonly Func<ClientWebSocket>? _socketFactory;
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private readonly object _sendLock = new();
    private bool _connected;
    private bool _disposed;
    private bool _connectedForTest;

    public AssemblyAiRealtimeClient(Func<ClientWebSocket>? socketFactory = null)
    {
        _socketFactory = socketFactory;
    }

    public bool IsConnected
    {
        get
        {
            lock (_sendLock)
            {
                if (_connectedForTest) return true;
                return _connected && _socket?.State == WebSocketState.Open;
            }
        }
    }

    /// <summary>PCM chunks accepted while <see cref="MarkConnectedForTest"/> is active (unit tests).</summary>
    internal List<byte[]> SentPcmForTest { get; } = [];

    /// <summary>JSON text frames sent while <see cref="MarkConnectedForTest"/> is active (unit tests).</summary>
    internal List<string> SentTextForTest { get; } = [];

    /// <summary>Marks the client connected without a live socket so unit tests can drive event/PCM paths.</summary>
    internal void MarkConnectedForTest()
    {
        lock (_sendLock) _connectedForTest = true;
    }

    public event Action<AssemblyAiSessionEvent>? EventReceived;
    public event Action<string>? Faulted;

    /// <summary>Builds the v3 WebSocket URL with the required query parameters.</summary>
    public static string BuildUrl(
        AssemblyAiRealtimeMode mode = AssemblyAiRealtimeMode.Balanced,
        int sampleRate = DefaultSampleRate,
        bool languageDetection = true,
        string? endpoint = null)
    {
        // Omitting language_codes enables native code-switching across the model's 32 languages.
        var parts = new List<string>
        {
            "sample_rate=" + Uri.EscapeDataString(Math.Max(8_000, sampleRate).ToString()),
            "speech_model=" + Uri.EscapeDataString(SpeechModel),
            "mode=" + Uri.EscapeDataString(mode.ToQueryValue()),
        };
        if (languageDetection)
            parts.Add("language_detection=true");
        string baseUrl = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();
        return baseUrl + "?" + string.Join('&', parts);
    }

    public static AssemblyAiSessionEvent? ParseEvent(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return null;
            string type = typeEl.GetString() ?? string.Empty;
            return type switch
            {
                "Begin" => new AssemblyAiSessionEvent(
                    AssemblyAiEventKind.Begin,
                    SessionId: root.TryGetProperty("id", out var id) ? id.GetString() : null),
                "SpeechStarted" => new AssemblyAiSessionEvent(AssemblyAiEventKind.SpeechStarted),
                "Turn" => new AssemblyAiSessionEvent(
                    AssemblyAiEventKind.Turn,
                    Transcript: root.TryGetProperty("transcript", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                    EndOfTurn: root.TryGetProperty("end_of_turn", out var eot) && eot.ValueKind == JsonValueKind.True,
                    LanguageCode: root.TryGetProperty("language_code", out var lang) ? lang.GetString() : null),
                "Termination" => new AssemblyAiSessionEvent(AssemblyAiEventKind.Termination),
                _ => new AssemblyAiSessionEvent(AssemblyAiEventKind.Unknown, RawType: type),
            };
        }
        catch
        {
            return null;
        }
    }

    public async Task ConnectAsync(string apiKey, AssemblyAiRealtimeMode mode, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("AssemblyAI API key is required.", nameof(apiKey));

        // Unit tests mark the client connected without a live socket.
        lock (_sendLock)
        {
            if (_connectedForTest)
                return;
        }

        await DisconnectAsync().ConfigureAwait(false);

        var socket = _socketFactory?.Invoke() ?? new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", apiKey.Trim());
        // Streaming auth uses the raw key; do not add a Bearer prefix.
        string url = BuildUrl(mode);
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        link.CancelAfter(TimeSpan.FromSeconds(15));
        await socket.ConnectAsync(new Uri(url), link.Token).ConfigureAwait(false);

        lock (_sendLock)
        {
            _socket = socket;
            _connected = true;
            _receiveCts = new CancellationTokenSource();
            _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token), CancellationToken.None);
        }
    }

    public async Task SendPcm16Async(ReadOnlyMemory<byte> pcmBytes, CancellationToken ct = default)
    {
        if (pcmBytes.IsEmpty) return;
        ClientWebSocket? socket = null;
        lock (_sendLock)
        {
            if (_connectedForTest)
            {
                SentPcmForTest.Add(pcmBytes.ToArray());
                return;
            }
            if (!_connected || _socket is not { State: WebSocketState.Open } open)
                return;
            socket = open;
        }
        await socket.SendAsync(pcmBytes, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
    }

    public Task SendPcm16Async(ReadOnlySpan<short> samples, CancellationToken ct = default)
    {
        if (samples.IsEmpty) return Task.CompletedTask;
        var bytes = new byte[samples.Length * sizeof(short)];
        for (int i = 0; i < samples.Length; i++)
        {
            short s = samples[i];
            bytes[i * 2] = (byte)s;
            bytes[i * 2 + 1] = (byte)(s >> 8);
        }
        return SendPcm16Async(bytes, ct);
    }

    /// <summary>Ends the current turn immediately so Push-to-Talk release gets a final transcript without waiting on silence.</summary>
    public Task ForceEndpointAsync(CancellationToken ct = default) =>
        SendTextAsync("""{"type":"ForceEndpoint"}""", ct);

    public Task TerminateAsync(CancellationToken ct = default) =>
        SendTextAsync("""{"type":"Terminate"}""", ct);

    private async Task SendTextAsync(string json, CancellationToken ct)
    {
        ClientWebSocket? socket = null;
        lock (_sendLock)
        {
            if (_connectedForTest)
            {
                SentTextForTest.Add(json);
                return;
            }
            if (_socket is not { State: WebSocketState.Open } open) return;
            socket = open;
        }
        try
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, timeout.Token).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task DisconnectAsync()
    {
        ClientWebSocket? socket;
        CancellationTokenSource? receiveCts;
        Task? receiveTask;
        lock (_sendLock)
        {
            socket = _socket;
            receiveCts = _receiveCts;
            receiveTask = _receiveTask;
            _socket = null;
            _receiveCts = null;
            _receiveTask = null;
            _connected = false;
        }

        if (socket is { State: WebSocketState.Open })
        {
            try { await TerminateAsync().ConfigureAwait(false); } catch { }
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        try { receiveCts?.Cancel(); } catch { }
        if (receiveTask is not null)
        {
            try { await receiveTask.ConfigureAwait(false); } catch { }
        }
        try { receiveCts?.Dispose(); } catch { }
        try { socket?.Dispose(); } catch { }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buf = new byte[16_384];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ClientWebSocket? socket;
                lock (_sendLock) socket = _socket;
                if (socket is not { State: WebSocketState.Open }) break;

                using var msg = new MemoryStream(4_096);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buf, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    msg.Write(buf, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                string json = Encoding.UTF8.GetString(msg.GetBuffer(), 0, (int)msg.Length);
                var parsed = ParseEvent(json);
                if (parsed is not null) EventReceived?.Invoke(parsed);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Faulted?.Invoke(ex.Message);
        }
        finally
        {
            lock (_sendLock) _connected = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync().ConfigureAwait(false);
    }
}

public enum AssemblyAiRealtimeMode
{
    Balanced,
    MinLatency,
    MaxAccuracy,
}

public static class AssemblyAiRealtimeModeExtensions
{
    public static string ToQueryValue(this AssemblyAiRealtimeMode mode) => mode switch
    {
        AssemblyAiRealtimeMode.MinLatency => "min_latency",
        AssemblyAiRealtimeMode.MaxAccuracy => "max_accuracy",
        _ => "balanced",
    };

    public static string DisplayName(this AssemblyAiRealtimeMode mode) => mode switch
    {
        AssemblyAiRealtimeMode.MinLatency => "Lowest latency",
        AssemblyAiRealtimeMode.MaxAccuracy => "Highest accuracy",
        _ => "Balanced",
    };

    public static string Detail(this AssemblyAiRealtimeMode mode) => mode switch
    {
        AssemblyAiRealtimeMode.MinLatency => "Fast confirmations and short replies.",
        AssemblyAiRealtimeMode.MaxAccuracy => "A little more delay when accuracy matters most.",
        _ => "Strong all-around voice agent performance.",
    };

    public static AssemblyAiRealtimeMode Parse(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "min_latency" or "minlatency" => AssemblyAiRealtimeMode.MinLatency,
            "max_accuracy" or "maxaccuracy" => AssemblyAiRealtimeMode.MaxAccuracy,
            _ => AssemblyAiRealtimeMode.Balanced,
        };
}

public enum AssemblyAiEventKind
{
    Begin,
    SpeechStarted,
    Turn,
    Termination,
    Unknown,
}

public sealed record AssemblyAiSessionEvent(
    AssemblyAiEventKind Kind,
    string? Transcript = null,
    bool EndOfTurn = false,
    string? SessionId = null,
    string? LanguageCode = null,
    string? RawType = null);
