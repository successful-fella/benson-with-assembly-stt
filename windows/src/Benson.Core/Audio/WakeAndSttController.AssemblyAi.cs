using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.State;

namespace Benson.Core.Audio;

public sealed partial class WakeAndSttController
{
    /// <summary>~500 ms of 16-bit mono PCM at 16 kHz while the WebSocket is still connecting.</summary>
    private const int AssemblyAiConnectBufferMaxBytes = 16_000; // 500 ms * 16 kHz * 2 bytes

    /// <summary>Grace window after PTT release to wait for <c>end_of_turn</c> after <c>ForceEndpoint</c>.</summary>
    private static readonly TimeSpan AssemblyAiPttReleaseGrace = TimeSpan.FromMilliseconds(1_200);

    private readonly object _assemblyLock = new();
    private AssemblyAiRealtimeClient? _assemblyClient;
    private CancellationTokenSource? _assemblyConnectCts;
    private readonly List<byte> _assemblyPcmScratch = new(AssemblyAiRealtimeClient.RecommendedChunkSamples * 2 * 2);
    private readonly List<byte> _assemblyConnectBuffer = new(AssemblyAiConnectBufferMaxBytes);
    private string _assemblyPartial = string.Empty;
    private bool _assemblyTurnCommitted;
    /// <summary>Final end-of-turn text from AssemblyAI; CommitCommand delivers it without local refine.</summary>
    private string? _assemblyFinalTranscript;
    private int _assemblySessionGeneration;
    private bool _assemblyConnecting;
    private bool _assemblyPttActive;
    private TaskCompletionSource<bool>? _assemblyEndOfTurnSignal;
    private int _assemblyPttFinalizeGate;

    /// <summary>Tests inject a client factory; production builds a live WebSocket client.</summary>
    internal Func<AssemblyAiRealtimeClient>? AssemblyClientFactory { get; set; }

    /// <summary>True while an AssemblyAI v3 socket is open for the active Push-to-Talk hold.</summary>
    internal bool IsAssemblyAiSessionOpen
    {
        get { lock (_assemblyLock) return _assemblyClient?.IsConnected == true; }
    }

    /// <summary>True after an end-of-turn was accepted and before the turn state is reset.</summary>
    internal bool AssemblyAiTurnCommittedForTest
    {
        get { lock (_assemblyLock) return _assemblyTurnCommitted; }
    }

    /// <summary>Bytes buffered while the AssemblyAI socket was still connecting (unit tests).</summary>
    internal int AssemblyAiConnectBufferBytesForTest
    {
        get { lock (_assemblyLock) return _assemblyConnectBuffer.Count; }
    }

    private bool WantsAssemblyAiCommandStt => _appState.UsesAssemblyAiCommandStt;

    /// <summary>
    /// While Push-to-Talk + AssemblyAI is active, local Earlybird/Parakeet must not capture or commit commands.
    /// Confirmation prompts and idle/wake listening stay on local ASR (AssemblyAI stays closed).
    /// </summary>
    private bool SuppressesLocalCommandStt
    {
        get
        {
            if (!WantsAssemblyAiCommandStt) return false;
            if (_appState.Phase == JarvisPhase.Confirming) return false;
            lock (_assemblyLock) return _assemblyPttActive;
        }
    }

    private bool IsAssemblyAiPushToTalkActive
    {
        get { lock (_assemblyLock) return _assemblyPttActive; }
    }

    /// <summary>
    /// AssemblyAI opens only for Push-to-Talk — never for open-mic / wake / idle / confirmation.
    /// </summary>
    private void SyncAssemblyAiSession()
    {
        if (_disposed) return;
        bool wantPtt;
        lock (_stateLock) wantPtt = _capturedViaPushToTalk;
        bool want = WantsAssemblyAiCommandStt
                    && wantPtt
                    && _appState.IsWakeListeningEnabled
                    && !_appState.IsListeningPausedForLock
                    && !_appState.IsMuted
                    && _appState.Phase != JarvisPhase.Confirming;
        if (!want)
            _ = CloseAssemblyAiSessionAsync();
    }

    private void BeginAssemblyAiPushToTalk()
    {
        if (!WantsAssemblyAiCommandStt || _disposed) return;
        if (_appState.Phase == JarvisPhase.Confirming) return;
        lock (_assemblyLock)
        {
            _assemblyPttActive = true;
            Interlocked.Exchange(ref _assemblyPttFinalizeGate, 0);
            _assemblyEndOfTurnSignal = null;
            _assemblyConnectBuffer.Clear();
            ResetAssemblyAiTurnStateLocked();
            _assemblyPcmScratch.Clear();
        }
        ClearLocalCommandCaptureForAssemblyAi();
        _ = EnsureAssemblyAiSessionAsync();
    }

    private void EndAssemblyAiPushToTalk()
    {
        if (!WantsAssemblyAiCommandStt) return;
        // Serialize release finalization; Begin may have already been called again only after sleep.
        if (Interlocked.CompareExchange(ref _assemblyPttFinalizeGate, 1, 0) != 0) return;
        _ = FinalizeAssemblyAiPushToTalkAsync();
    }

    private async Task FinalizeAssemblyAiPushToTalkAsync()
    {
        try
        {
            // If the socket is still connecting, wait briefly so the connect buffer can flush first.
            var connectDeadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
            while (DateTime.UtcNow < connectDeadline)
            {
                bool connecting;
                lock (_assemblyLock) connecting = _assemblyConnecting && _assemblyClient?.IsConnected != true;
                if (!connecting) break;
                try { await Task.Delay(20).ConfigureAwait(false); } catch { break; }
            }

            // Flush remaining scratch + any connect buffer, then force the turn to end.
            await FlushAssemblyAiPcmAsync(forceAll: true).ConfigureAwait(false);
            AssemblyAiRealtimeClient? client;
            TaskCompletionSource<bool> signal;
            lock (_assemblyLock)
            {
                client = _assemblyClient;
                signal = _assemblyEndOfTurnSignal ?? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _assemblyEndOfTurnSignal = signal;
            }

            if (client is not null)
            {
                try { await client.ForceEndpointAsync().ConfigureAwait(false); }
                catch { }
            }

            // Wait briefly for end_of_turn; fall back to the latest non-empty partial.
            try
            {
                using var timeout = new CancellationTokenSource(AssemblyAiPttReleaseGrace);
                await signal.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }

            string? finalText;
            lock (_assemblyLock)
            {
                finalText = _assemblyFinalTranscript;
                if (string.IsNullOrWhiteSpace(finalText))
                    finalText = string.IsNullOrWhiteSpace(_assemblyPartial) ? null : _assemblyPartial.Trim();
                if (!string.IsNullOrWhiteSpace(finalText))
                    _assemblyFinalTranscript = CloudSttClient.CleanCloudTranscript(finalText, _appState.WakeWord);
            }

            bool hasText;
            lock (_stateLock)
            {
                hasText = !string.IsNullOrWhiteSpace(_assemblyFinalTranscript) || _latestCommandText.Length > 0;
                if (!string.IsNullOrWhiteSpace(_assemblyFinalTranscript) && _latestCommandText.Length == 0)
                    _latestCommandText = _assemblyFinalTranscript!;
            }

            if (hasText)
                CommitCommand();
            else
            {
                lock (_stateLock)
                {
                    _capturedViaPushToTalk = false;
                    ResetCaptureFieldsLocked();
                }
            }
        }
        finally
        {
            lock (_assemblyLock) _assemblyPttActive = false;
            await CloseAssemblyAiSessionAsync().ConfigureAwait(false);
            // Stop open-mic listening until the next Push-to-Talk hold (no AssemblyAI credits while idle).
            ForceSleep();
        }
    }

    private async Task EnsureAssemblyAiSessionAsync()
    {
        string? apiKey = _appState.AssemblyAiApiKey;
        if (string.IsNullOrWhiteSpace(apiKey)) return;
        if (!IsAssemblyAiPushToTalkActive) return;

        AssemblyAiRealtimeClient client;
        CancellationTokenSource cts;
        int generation;
        lock (_assemblyLock)
        {
            if (_disposed || !_assemblyPttActive) return;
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
            byte[]? buffered;
            lock (_assemblyLock)
            {
                if (generation != _assemblySessionGeneration || _disposed || !_assemblyPttActive)
                {
                    _assemblyConnecting = false;
                    _ = client.DisposeAsync().AsTask();
                    return;
                }
                _assemblyConnecting = false;
                buffered = _assemblyConnectBuffer.Count > 0 ? _assemblyConnectBuffer.ToArray() : null;
                _assemblyConnectBuffer.Clear();
            }
            _appState.AppendLog("AssemblyAI STT 3.7 Realtime Agent: session open (Push-to-Talk)");
            if (buffered is { Length: > 0 })
                await client.SendPcm16Async(buffered).ConfigureAwait(false);
            FlushAssemblyAiPcmLocked(forceAll: false);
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
            _assemblyConnectBuffer.Clear();
            ResetAssemblyAiTurnStateLocked();
            _assemblyPcmScratch.Clear();
            _assemblySessionGeneration++;
            _assemblyEndOfTurnSignal = null;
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

    private void ResetAssemblyAiTurnState()
    {
        lock (_assemblyLock) ResetAssemblyAiTurnStateLocked();
    }

    private void FeedAssemblyAiPcm(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.IsEmpty) return;
        if (!IsAssemblyAiPushToTalkActive) return;

        AssemblyAiRealtimeClient? client = null;
        byte[]? toSend = null;
        lock (_assemblyLock)
        {
            if (!_assemblyPttActive || _assemblyTurnCommitted) return;

            for (int i = 0; i < pcm16k.Length; i++)
            {
                short s = pcm16k[i];
                byte lo = (byte)s;
                byte hi = (byte)(s >> 8);
                if (_assemblyConnecting || _assemblyClient?.IsConnected != true)
                {
                    if (_assemblyConnectBuffer.Count < AssemblyAiConnectBufferMaxBytes)
                    {
                        _assemblyConnectBuffer.Add(lo);
                        if (_assemblyConnectBuffer.Count < AssemblyAiConnectBufferMaxBytes)
                            _assemblyConnectBuffer.Add(hi);
                    }
                    continue;
                }

                _assemblyPcmScratch.Add(lo);
                _assemblyPcmScratch.Add(hi);
            }

            client = _assemblyClient;
            int wantBytes = AssemblyAiRealtimeClient.RecommendedChunkSamples * 2;
            if (client?.IsConnected == true && _assemblyPcmScratch.Count >= wantBytes)
            {
                toSend = _assemblyPcmScratch.ToArray();
                _assemblyPcmScratch.Clear();
            }
        }
        if (client is not null && toSend is not null)
            _ = client.SendPcm16Async(toSend);
    }

    private void FlushAssemblyAiPcmLocked(bool forceAll) =>
        _ = FlushAssemblyAiPcmAsync(forceAll);

    private async Task FlushAssemblyAiPcmAsync(bool forceAll)
    {
        AssemblyAiRealtimeClient? client;
        byte[]? connect;
        byte[]? scratch;
        lock (_assemblyLock)
        {
            client = _assemblyClient;
            if (client?.IsConnected != true) return;
            connect = _assemblyConnectBuffer.Count > 0 ? _assemblyConnectBuffer.ToArray() : null;
            _assemblyConnectBuffer.Clear();
            if (_assemblyPcmScratch.Count == 0)
                scratch = null;
            else if (!forceAll && _assemblyPcmScratch.Count < AssemblyAiRealtimeClient.RecommendedChunkSamples * 2)
                scratch = null;
            else
            {
                scratch = _assemblyPcmScratch.ToArray();
                _assemblyPcmScratch.Clear();
            }
        }
        if (connect is { Length: > 0 })
        {
            try { await client.SendPcm16Async(connect).ConfigureAwait(false); } catch { }
        }
        if (scratch is { Length: > 0 })
        {
            try { await client.SendPcm16Async(scratch).ConfigureAwait(false); } catch { }
        }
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
                _appState.AppendLog("AssemblyAI STT 3.7 Realtime Agent: session terminated");
                break;
        }
    }

    private void HandleAssemblyAiTurn(AssemblyAiSessionEvent ev)
    {
        string transcript = (ev.Transcript ?? string.Empty).Trim();
        if (transcript.Length == 0 && !ev.EndOfTurn) return;

        lock (_assemblyLock)
        {
            if (transcript.Length > 0)
                _assemblyPartial = transcript;
            if (!ev.EndOfTurn) return;
            if (_assemblyTurnCommitted && !string.IsNullOrEmpty(_assemblyFinalTranscript)) return;
            _assemblyTurnCommitted = true;
            if (transcript.Length > 0)
                _assemblyFinalTranscript = transcript;
            else if (!string.IsNullOrWhiteSpace(_assemblyPartial))
                _assemblyFinalTranscript = _assemblyPartial;
            _assemblyEndOfTurnSignal?.TrySetResult(true);
        }

        string cleaned = CloudSttClient.CleanCloudTranscript(_assemblyFinalTranscript ?? transcript, _appState.WakeWord);
        if (cleaned.Length == 0)
        {
            ResetAssemblyAiTurnState();
            return;
        }

        lock (_assemblyLock) _assemblyFinalTranscript = cleaned;

        // While PTT is still held, mirror live text into the capture buffer; commit happens on release.
        lock (_stateLock)
        {
            if (_disposed) return;
            _latestCommandText = cleaned;
        }
    }

    /// <summary>Consumes a final AssemblyAI transcript for CommitCommand, or null when none is pending.</summary>
    private string? TakeAssemblyAiFinalTranscript()
    {
        lock (_assemblyLock)
        {
            var text = _assemblyFinalTranscript;
            _assemblyFinalTranscript = null;
            _assemblyTurnCommitted = false;
            _assemblyPartial = string.Empty;
            return text;
        }
    }

    /// <summary>
    /// Clears residual Earlybird/Windows command capture so local English-only text cannot double-fire
    /// while AssemblyAI owns Push-to-Talk.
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
                // Keep PTT capture flags; only clear transcript residue from local engines.
                _latestCommandText = string.Empty;
                _lastProcessedTranscriptLength = 0;
                BeginTranscriptLocked();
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

    /// <summary>Test helper: attach a connected client as the live AssemblyAI PTT session.</summary>
    internal void AttachAssemblyAiClientForTest(AssemblyAiRealtimeClient client, bool pttActive = true)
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
            _assemblyConnectBuffer.Clear();
            _assemblyConnecting = false;
            _assemblyPttActive = pttActive;
            _assemblyClient = client;
            client.EventReceived += OnAssemblyAiEvent;
            client.Faulted += OnAssemblyAiFault;
            client.MarkConnectedForTest();
        }
    }

    /// <summary>Test helper: mark the session as connecting so PCM is buffered until connect completes.</summary>
    internal AssemblyAiRealtimeClient MarkAssemblyAiConnectingForTest()
    {
        lock (_assemblyLock)
        {
            _assemblyPttActive = true;
            _assemblyConnecting = true;
            if (_assemblyClient is null)
            {
                var client = new AssemblyAiRealtimeClient();
                _assemblyClient = client;
                client.EventReceived += OnAssemblyAiEvent;
                client.Faulted += OnAssemblyAiFault;
            }
            return _assemblyClient!;
        }
    }

    /// <summary>Test helper: finish connect and flush the connect buffer into the client.</summary>
    internal async Task CompleteAssemblyAiConnectForTestAsync()
    {
        AssemblyAiRealtimeClient? client;
        byte[]? buffered;
        lock (_assemblyLock)
        {
            client = _assemblyClient;
            _assemblyConnecting = false;
            client?.MarkConnectedForTest();
            buffered = _assemblyConnectBuffer.Count > 0 ? _assemblyConnectBuffer.ToArray() : null;
            _assemblyConnectBuffer.Clear();
        }
        if (client is not null && buffered is { Length: > 0 })
            await client.SendPcm16Async(buffered).ConfigureAwait(false);
    }

    internal void RaiseAssemblyAiEventForTest(AssemblyAiSessionEvent ev) => OnAssemblyAiEvent(ev);

    internal void FeedAssemblyAiPcmForTest(ReadOnlySpan<short> pcm16k) => FeedAssemblyAiPcm(pcm16k);

    internal bool AssemblyAiPttActiveForTest
    {
        get { lock (_assemblyLock) return _assemblyPttActive; }
    }
}
