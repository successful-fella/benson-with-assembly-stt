using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Security;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// AssemblyAI awake-session regressions: multi-turn commit reset, local STT suppression, reconnect.
/// </summary>
[TestFixture]
public sealed class AssemblyAiWakeAndSttControllerTests
{
    private sealed class Rig : IDisposable
    {
        private readonly string _dir;
        public AppState State { get; }
        public WakeAndSttController Voice { get; }
        public List<string> Commands { get; } = [];
        public List<string> Steering { get; } = [];

        public Rig()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"benson-assembly-wake-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            var secrets = new InMemorySecretStore();
            Assert.That(secrets.Save("test-assembly-key", SecretAccount.AssemblyAI), Is.True);
            State = new AppState(
                secrets,
                earlybirdAvailable: false,
                settingsPath: Path.Combine(_dir, "settings.json"),
                eventsLogPath: Path.Combine(_dir, "events.log"))
            {
                WakeWord = "benson",
                EnableChimes = false,
                CommandSttProvider = CommandSttProvider.AssemblyAI,
                AssemblyAiMode = AssemblyAiRealtimeMode.Balanced,
            };
            State.RefreshSecretStatus();
            Assert.That(State.UsesAssemblyAiCommandStt, Is.True);

            Voice = new WakeAndSttController(
                State,
                new VoiceTurnPolicyTests.FakeAudioCaptureService(),
                new EarlybirdLocalStt(),
                new VoiceTurnPolicyTests.FakeParakeetStt(),
                new VoiceTurnPolicyTests.FakeSileroVad(),
                new VoiceTurnPolicyTests.FakeWindowsSpeechEngine(),
                new VoiceTurnPolicyTests.FakeSoundCuePlayer(),
                hasRunningTask: () => false);
            Voice.CommandCommitted += (cmd, _) => Commands.Add(cmd);
            Voice.SteeringNoteReceived += (cmd, _) => Steering.Add(cmd);
            Voice.Start();
            State.IsSessionAwake = true;
            Voice.AttachAssemblyAiClientForTest(new AssemblyAiRealtimeClient());
        }

        public void EndOfTurn(string transcript) =>
            Voice.RaiseAssemblyAiEventForTest(new AssemblyAiSessionEvent(
                AssemblyAiEventKind.Turn, Transcript: transcript, EndOfTurn: true));

        public void Dispose()
        {
            Voice.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    [Test]
    public void MultiTurnAwakeSession_ResetsTurnCommittedAndCommitsBothUtterances()
    {
        using var rig = new Rig();
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.True);

        rig.EndOfTurn("Can you move to desktop?");
        Assert.That(rig.Commands, Is.EqualTo(new[] { "Can you move to desktop?" }));
        Assert.That(rig.Voice.AssemblyAiTurnCommittedForTest, Is.False, "turn flag must reset after commit");

        // PCM must be accepted again after the first turn (would no-op if _assemblyTurnCommitted stayed true).
        var pcm = new short[AssemblyAiRealtimeClient.RecommendedChunkSamples];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i % 200);
        Assert.DoesNotThrow(() => rig.Voice.FeedAssemblyAiPcmForTest(pcm));

        rig.EndOfTurn("Desktop पे जाओ।");
        Assert.That(rig.Commands, Is.EqualTo(new[] { "Can you move to desktop?", "Desktop पे जाओ।" }));
        Assert.That(rig.Voice.AssemblyAiTurnCommittedForTest, Is.False);
    }

    [Test]
    public void LocalEarlybirdDoesNotCommitWhileAssemblyAiOwnsAwakeSession()
    {
        using var rig = new Rig();
        Assert.That(rig.State.IsSessionAwake, Is.True);
        Assert.That(rig.State.UsesAssemblyAiCommandStt, Is.True);

        // Garbled local wake residual / parallel Earlybird must be ignored.
        rig.Voice.HandleTranscriptForTest("Heavens and", isFinal: true);
        rig.Voice.HandleTranscriptForTest("Hey, Rensselaer", isFinal: true);
        Assert.That(rig.Commands, Is.Empty);

        rig.EndOfTurn("नहीं, मेरा मतलब है कि सब चीजें मिनिमाइज करके डेक्सटॉप पर जाओ।");
        Assert.That(rig.Commands, Has.Count.EqualTo(1));
        Assert.That(rig.Commands[0], Does.Contain("डेक्सटॉप"));

        // Still ignored after an AssemblyAI commit in the same awake session.
        rig.Voice.HandleTranscriptForTest("Media vazari here.", isFinal: true);
        Assert.That(rig.Commands, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task TerminationWhileAwake_ReconnectsAssemblyAiSession()
    {
        using var rig = new Rig();
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.True);

        // Closing the attached client simulates a server Termination leaving IsConnected false;
        // the controller should schedule a reconnect while still awake.
        var first = new AssemblyAiRealtimeClient();
        first.MarkConnectedForTest();
        rig.Voice.AttachAssemblyAiClientForTest(first);

        var reconnects = 0;
        rig.Voice.AssemblyClientFactory = () =>
        {
            Interlocked.Increment(ref reconnects);
            var next = new AssemblyAiRealtimeClient();
            next.MarkConnectedForTest();
            // ConnectAsync would fail without a socket; EnsureAssemblyAiSessionAsync catches and may retry.
            // For this test we only need the factory to be invoked after Termination scheduling.
            return next;
        };

        // Force Disconnect so IsConnected becomes false, then raise Termination to schedule reconnect.
        await first.DisposeAsync();
        rig.Voice.RaiseAssemblyAiEventForTest(new AssemblyAiSessionEvent(AssemblyAiEventKind.Termination));

        // Reconnect uses a short backoff (~350ms) then EnsureAssemblyAiSessionAsync.
        await Task.Delay(800);
        Assert.That(reconnects, Is.GreaterThanOrEqualTo(1), "should attempt reconnect while still awake");
        Assert.That(rig.State.IsSessionAwake, Is.True);
    }
}
