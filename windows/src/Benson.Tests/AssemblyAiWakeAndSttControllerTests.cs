using Benson.Core.Audio;
using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Security;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>
/// AssemblyAI is Push-to-Talk only: open on press, buffer while connecting, commit+close on release.
/// Confirmations stay on local ASR with AssemblyAI closed.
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

        public Rig(bool startAwake = false)
        {
            _dir = Path.Combine(Path.GetTempPath(), $"benson-assembly-ptt-{Guid.NewGuid():N}");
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
                PushToTalkMode = PushToTalkMode.Command,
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
            Voice.Start();
            if (startAwake) State.IsSessionAwake = true;
        }

        public void Dispose()
        {
            Voice.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }
    }

    [Test]
    public void AwakeWithoutPtt_DoesNotOpenAssemblyAi()
    {
        using var rig = new Rig(startAwake: true);
        Assert.That(rig.State.IsSessionAwake, Is.True);
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False);
        Assert.That(rig.Voice.AssemblyAiPttActiveForTest, Is.False);

        // Local open-mic text must not be blocked when AssemblyAI is not on PTT.
        rig.Voice.HandleTranscriptForTest("Benson, open notepad", isFinal: true);
        Assert.That(rig.Commands, Is.Not.Empty);
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False);
    }

    [Test]
    public async Task PushToTalk_OpensAssemblyAiOnlyWhileHeld_ThenClosesAfterCommit()
    {
        using var rig = new Rig();
        AssemblyAiRealtimeClient? live = null;
        rig.Voice.AssemblyClientFactory = () =>
        {
            live = new AssemblyAiRealtimeClient();
            live.MarkConnectedForTest();
            return live;
        };

        // Press PTT: session becomes awake and AssemblyAI connects (test client skips real WS).
        rig.Voice.BeginPushToTalkCapture();
        Assert.That(rig.State.IsSessionAwake, Is.True);
        Assert.That(rig.Voice.AssemblyAiPttActiveForTest, Is.True);

        for (int i = 0; i < 40 && !rig.Voice.IsAssemblyAiSessionOpen; i++)
            await Task.Delay(25);
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.True);
        Assert.That(live, Is.Not.Null);

        // Local Earlybird must not race while PTT + AssemblyAI is active.
        rig.Voice.HandleTranscriptForTest("Heavens and", isFinal: true);
        Assert.That(rig.Commands, Is.Empty);

        // Release: ForceEndpoint + final turn → commit → close → sleep.
        var release = Task.Run(async () =>
        {
            await Task.Delay(40);
            rig.Voice.RaiseAssemblyAiEventForTest(new AssemblyAiSessionEvent(
                AssemblyAiEventKind.Turn, Transcript: "Desktop pe jao", EndOfTurn: true));
        });
        rig.Voice.EndPushToTalkCapture();
        await release;
        for (int i = 0; i < 40 && rig.Voice.IsAssemblyAiSessionOpen; i++)
            await Task.Delay(25);

        Assert.That(rig.Commands, Has.Some.Contain("Desktop").IgnoreCase);
        Assert.That(live!.SentTextForTest.Any(t => t.Contains("ForceEndpoint", StringComparison.Ordinal)), Is.True);
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False, "AssemblyAI must close after PTT");
        Assert.That(rig.Voice.AssemblyAiPttActiveForTest, Is.False);
        Assert.That(rig.State.IsSessionAwake, Is.False, "must stop listening until next PTT");
    }

    [Test]
    public async Task ConnectingPtt_BuffersPcmUntilConnected_ThenFlushes()
    {
        using var rig = new Rig();
        // Skip EnsureAssemblyAiSessionAsync's real connect: arm connecting state directly.
        rig.Voice.AssemblyClientFactory = () =>
        {
            var stub = new AssemblyAiRealtimeClient();
            stub.MarkConnectedForTest();
            return stub;
        };
        // Begin would start Ensure; instead mark connecting without completing connect.
        var client = new AssemblyAiRealtimeClient();
        rig.Voice.AttachAssemblyAiClientForTest(client, pttActive: true);
        // Re-enter connecting so PCM buffers instead of streaming.
        var connecting = rig.Voice.MarkAssemblyAiConnectingForTest();
        Assert.That(connecting, Is.SameAs(client));
        Assert.That(rig.Voice.AssemblyAiPttActiveForTest, Is.True);

        var pcm = new short[400]; // 25 ms
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i + 1);
        rig.Voice.FeedAssemblyAiPcmForTest(pcm);
        Assert.That(rig.Voice.AssemblyAiConnectBufferBytesForTest, Is.EqualTo(pcm.Length * 2));
        Assert.That(client.SentPcmForTest, Is.Empty, "must not stream while Connecting");

        await rig.Voice.CompleteAssemblyAiConnectForTestAsync();
        Assert.That(rig.Voice.AssemblyAiConnectBufferBytesForTest, Is.EqualTo(0));
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.True);
        Assert.That(client.SentPcmForTest.Sum(c => c.Length), Is.EqualTo(pcm.Length * 2),
            "buffered PCM must flush once connected");
    }

    [Test]
    public async Task PttRelease_UsesPartialWhenEndOfTurnIsLate()
    {
        using var rig = new Rig();
        AssemblyAiRealtimeClient? live = null;
        rig.Voice.AssemblyClientFactory = () =>
        {
            live = new AssemblyAiRealtimeClient();
            live.MarkConnectedForTest();
            return live;
        };

        rig.Voice.BeginPushToTalkCapture();
        for (int i = 0; i < 40 && !rig.Voice.IsAssemblyAiSessionOpen; i++)
            await Task.Delay(25);
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.True);

        // Partial only (no end_of_turn yet) — release should still commit via ForceEndpoint grace / partial fallback.
        rig.Voice.RaiseAssemblyAiEventForTest(new AssemblyAiSessionEvent(
            AssemblyAiEventKind.Turn, Transcript: "open telegram", EndOfTurn: false));

        _ = Task.Run(async () =>
        {
            await Task.Delay(80);
            rig.Voice.RaiseAssemblyAiEventForTest(new AssemblyAiSessionEvent(
                AssemblyAiEventKind.Turn, Transcript: "open telegram", EndOfTurn: true));
        });

        rig.Voice.EndPushToTalkCapture();
        for (int i = 0; i < 50 && (rig.Commands.Count == 0 || rig.Voice.IsAssemblyAiSessionOpen); i++)
            await Task.Delay(40);

        Assert.That(rig.Commands, Has.Some.Contain("telegram").IgnoreCase);
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False);
        Assert.That(rig.State.IsSessionAwake, Is.False);
        Assert.That(live, Is.Not.Null);
        Assert.That(live!.SentTextForTest.Any(t => t.Contains("ForceEndpoint", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public void ConfirmationPrompt_UsesLocalAsr_AndDoesNotOpenAssemblyAi()
    {
        using var rig = new Rig(startAwake: true);
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False);

        // Simulate an active confirmation card (local yes/no path).
        rig.State.PendingConfirmation = new PendingConfirmation(
            Summary: "Send message?",
            Reason: "Send to Preet",
            CommandPreview: "send");
        rig.State.Phase = JarvisPhase.Confirming;
        rig.Voice.ResetForConfirmation();

        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False);
        Assert.That(rig.Voice.AssemblyAiPttActiveForTest, Is.False);

        // Local confirmation speech must still be accepted (not suppressed by AssemblyAI ownership).
        Assert.DoesNotThrow(() => rig.Voice.HandleTranscriptForTest("yes", isFinal: true));
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False);

        // Even if PTT was pressed, entering confirmation closes AssemblyAI and clears PTT ownership.
        AssemblyAiRealtimeClient? live = null;
        rig.Voice.AssemblyClientFactory = () =>
        {
            live = new AssemblyAiRealtimeClient();
            live.MarkConnectedForTest();
            return live;
        };
        rig.State.Phase = JarvisPhase.Listening;
        rig.Voice.BeginPushToTalkCapture();
        Assert.That(rig.Voice.AssemblyAiPttActiveForTest, Is.True);

        rig.State.Phase = JarvisPhase.Confirming;
        rig.Voice.ResetForConfirmation();
        Assert.That(rig.Voice.IsAssemblyAiSessionOpen, Is.False);
        Assert.That(rig.Voice.AssemblyAiPttActiveForTest, Is.False);
    }
}
