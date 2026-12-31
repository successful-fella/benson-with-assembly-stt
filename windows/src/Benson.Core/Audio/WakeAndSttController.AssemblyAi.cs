using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.State;

namespace Benson.Core.Audio;

public sealed partial class WakeAndSttController
{
    private readonly object _assemblyLock = new();
    private AssemblyAiRealtimeClient? _assemblyClient;
    private CancellationTokenSource? _assemblyConnectCts;
    private readonly List<byte> _assemblyPcmScratch = new(AssemblyAiRealtimeClient.RecommendedChunkSamples * 2 * 2);
    private string _assemblyPartial = string.Empty;
    private bool _assemblyTurnCommitted;
    /// <summary>Final end-of-turn text from AssemblyAI; CommitCommand delivers it without local refine.</summary>
    private string? _assemblyFinalTranscript;
    private int _assemblySessionGeneration;

    /// <summary>Tests inject a client factory; production builds a live WebSocket client.</summary>
    internal Func<AssemblyAiRealtimeClient>? AssemblyClientFactory { get; set; }

    /// <summary>True while an AssemblyAI v3 socket is open for the active voice session.</summary>
    internal bool IsAssemblyAiSessionOpen
    {
        get { lock (_assemblyLock) return _assemblyClient?.IsConnected == true; }
    }

    private bool WantsAssemblyAiCommandStt => _appState.UsesAssemblyAiCommandStt;

    private void SyncAssemblyAiSession()
    {
        if (_disposed) return;
        bool want = WantsAssemblyAiCommandStt && _appState.IsSessionAwake && _appState.IsWakeListeningEnabled &&
                    !_appState.IsListeningPausedForLock && !_appState.IsMuted;
        if (want) _ = EnsureAssemblyAiSessionAsync();
        else _ = CloseAssemblyAiSessionAsync();
    }

    private async Task EnsureAssemblyAiSessionAsync()
    {
        string? apiKey = _appState.AssemblyAiApiKey;
        if (string.IsNullOrWhiteSpace(apiKey)) return;

        AssemblyAiRealtimeClient client;
        CancellationTokenSource cts;
        int generation;
        lock (_assemblyLock)
        {
            if (_disposed) return;
            if (_assemblyClient?.IsConnected == true) return;
            _assemblyConnectCts?.Cancel();
            _assemblyConnectCts?.Dispose();
            _assemblyConnectCts = new CancellationTokenSource();
            cts = _assemblyConnectCts;
            generation = ++_assemblySessionGeneration;
            _assemblyPartial = string.Empty;
            _assemblyTurnCommitted = false;
            _assemblyFinalTranscript = null;
            _assemblyPcmScratch.Clear();
            _assemblyClient?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            client = AssemblyClientFactory?.Invoke() ?? new AssemblyAiRealtimeClient();
            _assemblyClient = client;
            client.EventReceived += OnAssemblyAiEvent;
            client.Faulted += OnAssemblyAiFault;
        }

        try
        {
            await client.ConnectAsync(apiKey, _appState.AssemblyAiMode, cts.Token).ConfigureAwait(false);
            lock (_assemblyLock)
            {
                if (generation != _assemblySessionGeneration || _disposed)
                {
                    _ = client.DisposeAsync().AsTask();
                    return;
                }
            }
            _appState.AppendLog("AssemblyAI STT 3.7 Realtime Agent: session open");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _appState.AppendLog($"AssemblyAI connect failed: {ex.Message}");
            await CloseAssemblyAiSessionAsync().ConfigureAwait(false);
        }
    }

    private async Task CloseAssemblyAiSessionAsync()
    {
        AssemblyAiRealtimeClient? client;
        CancellationTokenSource? cts;
        lock (_assemblyLock)
        {
            client = _assemblyClient;
            cts = _assemblyConnectCts;
            _assemblyClient = null;
            _assemblyConnectCts = null;
            _assemblyPartial = string.Empty;
            _assemblyTurnCommitted = false;
            _assemblyFinalTranscript = null;
            _assemblyPcmScratch.Clear();
            _assemblySessionGeneration++;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        if (client is null) return;
        client.EventReceived -= OnAssemblyAiEvent;
        client.Faulted -= OnAssemblyAiFault;
        try { await client.DisposeAsync().ConfigureAwait(false); }
        catch { }
    }

    private void FeedAssemblyAiPcm(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.IsEmpty) return;
        AssemblyAiRealtimeClient? client;
        byte[]? toSend = null;
        lock (_assemblyLock)
        {
            client = _assemblyClient;
            if (client is null || !client.IsConnected || _assemblyTurnCommitted) return;
            for (int i = 0; i < pcm16k.Length; i++)
            {
                short s = pcm16k[i];
                _assemblyPcmScratch.Add((byte)s);
                _assemblyPcmScratch.Add((byte)(s >> 8));
            }
            int wantBytes = AssemblyAiRealtimeClient.RecommendedChunkSamples * 2;
            if (_assemblyPcmScratch.Count < wantBytes) return;
            toSend = _assemblyPcmScratch.ToArray();
            _assemblyPcmScratch.Clear();
        }
        if (client is null || toSend is null) return;
        _ = client.SendPcm16Async(toSend);
    }

    private void OnAssemblyAiFault(string message) =>
        _appState.AppendLog($"AssemblyAI fault: {message}");

    private void OnAssemblyAiEvent(AssemblyAiSessionEvent ev)
    {
        switch (ev.Kind)
        {
            case AssemblyAiEventKind.Begin:
                break;
            case AssemblyAiEventKind.SpeechStarted:
                if (IsTtsSpeaking?.Invoke() == true) StopTtsRequested?.Invoke();
                break;
            case AssemblyAiEventKind.Turn:
                HandleAssemblyAiTurn(ev);
                break;
            case AssemblyAiEventKind.Termination:
                break;
        }
    }

    private void HandleAssemblyAiTurn(AssemblyAiSessionEvent ev)
    {
        string transcript = (ev.Transcript ?? string.Empty).Trim();
        if (transcript.Length == 0) return;

        lock (_assemblyLock)
        {
            _assemblyPartial = transcript;
            if (!ev.EndOfTurn || _assemblyTurnCommitted) return;
            _assemblyTurnCommitted = true;
        }

        string cleaned = CloudSttClient.CleanCloudTranscript(transcript, _appState.WakeWord);
        if (cleaned.Length == 0)
        {
            // Bare wake / empty after strip: stay awake briefly for a follow-up, then idle timeout applies.
            lock (_assemblyLock) _assemblyTurnCommitted = false;
            return;
        }

        List<Action> events;
        lock (_stateLock)
        {
            if (_disposed || !_appState.IsSessionAwake) return;
            lock (_assemblyLock) _assemblyFinalTranscript = cleaned;
            if (!_isCommandActive)
            {
                events = ActivateCommandCaptureLocked(
                    initialCommand: cleaned,
                    asSteering: _hasRunningTask(),
                    viaWakeWord: false,
                    manualTrigger: false,
                    baseline: string.Empty);
            }
            else
            {
                _latestCommandText = cleaned;
                events = [];
            }
        }
        DispatchEvents(events);

        // Entity-aware end-of-turn: commit immediately so the prompt fires fast.
        if (_hasRunningTask())
        {
            SteeringNoteReceived?.Invoke(cleaned, true);
            lock (_assemblyLock)
            {
                _assemblyTurnCommitted = false;
                _assemblyFinalTranscript = null;
            }
        }
        else
        {
            CommitCommand();
        }
    }

    /// <summary>Consumes a final AssemblyAI transcript for CommitCommand, or null when none is pending.</summary>
    private string? TakeAssemblyAiFinalTranscript()
    {
        lock (_assemblyLock)
        {
            var text = _assemblyFinalTranscript;
            _assemblyFinalTranscript = null;
            return text;
        }
    }
}
