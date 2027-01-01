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
    private int _assemblyReconnectGeneration;
    private bool _assemblyConnecting;

    /// <summary>Tests inject a client factory; production builds a live WebSocket client.</summary>
    internal Func<AssemblyAiRealtimeClient>? AssemblyClientFactory { get; set; }

    /// <summary>True while an AssemblyAI v3 socket is open for the active voice session.</summary>
    internal bool IsAssemblyAiSessionOpen
    {
        get { lock (_assemblyLock) return _assemblyClient?.IsConnected == true; }
    }

    /// <summary>True after an end-of-turn was accepted and before the turn state is reset for the next utterance.</summary>
    internal bool AssemblyAiTurnCommittedForTest
    {
        get { lock (_assemblyLock) return _assemblyTurnCommitted; }
    }

    private bool WantsAssemblyAiCommandStt => _appState.UsesAssemblyAiCommandStt;

    /// <summary>
    /// While awake with AssemblyAI chosen, local Earlybird/Parakeet must not capture or commit commands.
    /// Wake-word detection stays local only when the session is sleeping.
    /// </summary>
    private bool SuppressesLocalCommandStt =>
        WantsAssemblyAiCommandStt && _appState.IsSessionAwake;

    /// <summary>AssemblyAI owns command STT for this awake session (connected or still connecting).</summary>
    private bool AssemblyAiCommandCaptureActive
    {
        get
        {
            if (!SuppressesLocalCommandStt) return false;
            lock (_assemblyLock) return _assemblyConnecting || _assemblyClient is not null;
        }
    }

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
            ResetAssemblyAiTurnStateLocked();
            _assemblyConnecting = true;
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
                    _assemblyConnecting = false;
                    _ = client.DisposeAsync().AsTask();
                    return;
                }
                _assemblyConnecting = false;
            }
            _appState.AppendLog("AssemblyAI STT 3.7 Realtime Agent: session open");
        }
        catch (OperationCanceledException)
        {
            lock (_assemblyLock) if (generation == _assemblySessionGeneration) _assemblyConnecting = false;
        }
        catch (Exception ex)
        {
            lock (_assemblyLock) if (generation == _assemblySessionGeneration) _assemblyConnecting = false;
            _appState.AppendLog($"AssemblyAI connect failed: {ex.Message}");
            await CloseAssemblyAiSessionAsync().ConfigureAwait(false);
            ScheduleAssemblyAiReconnect(reason: "connect-failed");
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
            _assemblyConnecting = false;
            ResetAssemblyAiTurnStateLocked();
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

    private void ResetAssemblyAiTurnStateLocked()
    {
        _assemblyPartial = string.Empty;
        _assemblyTurnCommitted = false;
        _assemblyFinalTranscript = null;
    }

    /// <summary>After a committed AssemblyAI turn (or a fresh recognition session), accept the next utterance.</summary>
    private void ResetAssemblyAiTurnState()
    {
        lock (_assemblyLock) ResetAssemblyAiTurnStateLocked();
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

    private void OnAssemblyAiFault(string message)
    {
        _appState.AppendLog($"AssemblyAI fault: {message}");
        ScheduleAssemblyAiReconnect(reason: "fault");
    }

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
                _appState.AppendLog("AssemblyAI STT 3.7 Realtime Agent: session terminated");
                ScheduleAssemblyAiReconnect(reason: "termination");
                break;
        }
    }

    private bool StillWantsAssemblyAiSession() =>
        !_disposed
        && WantsAssemblyAiCommandStt
        && _appState.IsSessionAwake
        && _appState.IsWakeListeningEnabled
        && !_appState.IsListeningPausedForLock
        && !_appState.IsMuted;

    private void ScheduleAssemblyAiReconnect(string reason)
    {
        if (!StillWantsAssemblyAiSession()) return;
        int generation = Interlocked.Increment(ref _assemblyReconnectGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350).ConfigureAwait(false);
                if (generation != _assemblyReconnectGeneration) return;
                if (!StillWantsAssemblyAiSession()) return;
                await CloseAssemblyAiSessionAsync().ConfigureAwait(false);
                if (generation != _assemblyReconnectGeneration) return;
                if (!StillWantsAssemblyAiSession()) return;
                _appState.AppendLog($"AssemblyAI reconnecting after {reason}");
                await EnsureAssemblyAiSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _appState.AppendLog($"AssemblyAI reconnect failed: {ex.Message}");
            }
        });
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
            ResetAssemblyAiTurnState();
            return;
        }

        // Local wake residual must not race this commit.
        ClearLocalCommandCaptureForAssemblyAi(cancelSilenceOnly: true);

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
            ResetAssemblyAiTurnState();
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
            // Critical: allow the next utterance in this awake session to stream and commit.
            _assemblyTurnCommitted = false;
            _assemblyPartial = string.Empty;
            return text;
        }
    }

    /// <summary>
    /// Clears residual Earlybird/Windows command capture so local English-only text cannot double-fire
    /// while AssemblyAI owns the awake session.
    /// </summary>
    private void ClearLocalCommandCaptureForAssemblyAi(bool cancelSilenceOnly = false)
    {
        bool resetEarlybird = false;
        lock (_stateLock)
        {
            if (_disposed) return;
            CancelAndDispose(ref _silenceTimerCts);
            CancelPendingBareWakeLocked();
            _latestEarlybirdUpdate = null;
            _saidMeanwhile = null;
            if (!cancelSilenceOnly)
            {
                _latestCommandText = string.Empty;
                ResetCaptureFieldsLocked();
                BeginTranscriptLocked();
                _lastProcessedTranscriptLength = 0;
                resetEarlybird = _usingEarlybird;
            }
        }
        if (resetEarlybird)
        {
            _earlybird.ResetStream();
            lock (_audioLock)
            {
                _earlybirdGateOpen = false;
                _earlybirdTrailingLeft = 0;
                _lastEarlybirdFedCursor = _ring.WriteCursor;
                _emittedIdleResetForSilence = false;
            }
        }
    }

    /// <summary>Test helper: attach a client as the live AssemblyAI session without opening a real WebSocket.</summary>
    internal void AttachAssemblyAiClientForTest(AssemblyAiRealtimeClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        lock (_assemblyLock)
        {
            _assemblyConnectCts?.Cancel();
            _assemblyConnectCts?.Dispose();
            _assemblyConnectCts = null;
            _assemblyClient?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _assemblySessionGeneration++;
            ResetAssemblyAiTurnStateLocked();
            _assemblyPcmScratch.Clear();
            _assemblyConnecting = false;
            _assemblyClient = client;
            client.EventReceived += OnAssemblyAiEvent;
            client.Faulted += OnAssemblyAiFault;
            client.MarkConnectedForTest();
        }
    }

    /// <summary>Test helper: raise a parsed AssemblyAI event on the controller.</summary>
    internal void RaiseAssemblyAiEventForTest(AssemblyAiSessionEvent ev) => OnAssemblyAiEvent(ev);

    /// <summary>Test helper: feed PCM the same way the mic path does while awake.</summary>
    internal void FeedAssemblyAiPcmForTest(ReadOnlySpan<short> pcm16k) => FeedAssemblyAiPcm(pcm16k);
}
