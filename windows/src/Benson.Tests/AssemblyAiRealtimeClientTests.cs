using Benson.Core.Models;
using Benson.Core.Networking;
using Benson.Core.Security;
using Benson.Core.State;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AssemblyAiRealtimeClientTests
{
    [Test]
    public void BuildUrl_UsesV3EndpointAndRealtimeAgentModel()
    {
        string url = AssemblyAiRealtimeClient.BuildUrl(AssemblyAiRealtimeMode.Balanced);
        Assert.That(url, Does.StartWith("wss://streaming.assemblyai.com/v3/ws?"));
        Assert.That(url, Does.Contain("speech_model=assemblyai-stt-3-7-realtime-agent"));
        Assert.That(url, Does.Contain("sample_rate=16000"));
        Assert.That(url, Does.Contain("mode=balanced"));
        Assert.That(url, Does.Contain("language_detection=true"));
        Assert.That(url, Does.Not.Contain("language_codes"), "omitting language_codes enables native code-switching");
        Assert.That(url, Does.Not.Contain("/v2/realtime"), "legacy /v2/realtime/ws returns HTTP 410");
    }

    [TestCase(AssemblyAiRealtimeMode.MinLatency, "min_latency")]
    [TestCase(AssemblyAiRealtimeMode.MaxAccuracy, "max_accuracy")]
    [TestCase(AssemblyAiRealtimeMode.Balanced, "balanced")]
    public void BuildUrl_ModePresets(AssemblyAiRealtimeMode mode, string query)
    {
        string url = AssemblyAiRealtimeClient.BuildUrl(mode);
        Assert.That(url, Does.Contain("mode=" + query));
    }

    [Test]
    public void ParseEvent_BeginSpeechStartedTurnTermination()
    {
        var begin = AssemblyAiRealtimeClient.ParseEvent("""{"type":"Begin","id":"abc"}""");
        Assert.That(begin?.Kind, Is.EqualTo(AssemblyAiEventKind.Begin));
        Assert.That(begin?.SessionId, Is.EqualTo("abc"));

        var started = AssemblyAiRealtimeClient.ParseEvent("""{"type":"SpeechStarted"}""");
        Assert.That(started?.Kind, Is.EqualTo(AssemblyAiEventKind.SpeechStarted));

        var partial = AssemblyAiRealtimeClient.ParseEvent("""{"type":"Turn","transcript":"open calendar","end_of_turn":false}""");
        Assert.That(partial?.Kind, Is.EqualTo(AssemblyAiEventKind.Turn));
        Assert.That(partial?.Transcript, Is.EqualTo("open calendar"));
        Assert.That(partial?.EndOfTurn, Is.False);

        var final = AssemblyAiRealtimeClient.ParseEvent(
            """{"type":"Turn","transcript":"open calendar","end_of_turn":true,"language_code":"en"}""");
        Assert.That(final?.EndOfTurn, Is.True);
        Assert.That(final?.LanguageCode, Is.EqualTo("en"));

        var term = AssemblyAiRealtimeClient.ParseEvent("""{"type":"Termination"}""");
        Assert.That(term?.Kind, Is.EqualTo(AssemblyAiEventKind.Termination));
    }

    [Test]
    public void ModeParsing_DefaultsToBalanced()
    {
        Assert.That(AssemblyAiRealtimeModeExtensions.Parse(null), Is.EqualTo(AssemblyAiRealtimeMode.Balanced));
        Assert.That(AssemblyAiRealtimeModeExtensions.Parse("balanced"), Is.EqualTo(AssemblyAiRealtimeMode.Balanced));
        Assert.That(AssemblyAiRealtimeModeExtensions.Parse("min_latency"), Is.EqualTo(AssemblyAiRealtimeMode.MinLatency));
        Assert.That(AssemblyAiRealtimeModeExtensions.Parse("max_accuracy"), Is.EqualTo(AssemblyAiRealtimeMode.MaxAccuracy));
        Assert.That(AssemblyAiRealtimeMode.Balanced.Detail(), Does.Contain("all-around"));
    }

    [Test]
    public void Settings_DefaultToLocalAndBalanced_AndAssemblyKeyIsSeparate()
    {
        Assert.That(Enum.GetNames<CommandSttProvider>(), Is.EquivalentTo(new[] { "Local", "AssemblyAI" }));
        Assert.That(SecretAccount.AssemblyAI.KeyName(), Is.EqualTo("assemblyai_api_key"));

        string dir = Path.Combine(Path.GetTempPath(), $"benson-assembly-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string settingsPath = Path.Combine(dir, "settings.json");
            string logPath = Path.Combine(dir, "events.log");
            var secrets = new InMemorySecretStore();
            var state = new AppState(secrets, earlybirdAvailable: true, settingsPath: settingsPath, eventsLogPath: logPath);
            Assert.That(state.CommandSttProvider, Is.EqualTo(CommandSttProvider.Local));
            Assert.That(state.AssemblyAiMode, Is.EqualTo(AssemblyAiRealtimeMode.Balanced));
            Assert.That(state.UsesAssemblyAiCommandStt, Is.False);

            state.CommandSttProvider = CommandSttProvider.AssemblyAI;
            state.AssemblyAiMode = AssemblyAiRealtimeMode.MinLatency;
            Assert.That(state.UsesAssemblyAiCommandStt, Is.False, "needs a saved key");

            Assert.That(secrets.Save("test-assembly-key", SecretAccount.AssemblyAI), Is.True);
            state.RefreshSecretStatus();
            Assert.That(state.HasAssemblyAiKey, Is.True);
            Assert.That(state.UsesAssemblyAiCommandStt, Is.True);
            Assert.That(state.AssemblyAiApiKey, Is.EqualTo("test-assembly-key"));

            string saved = File.ReadAllText(settingsPath);
            Assert.That(saved, Does.Contain("\"CommandSttProvider\""));
            Assert.That(saved, Does.Contain("AssemblyAI"));
            Assert.That(saved, Does.Contain("min_latency"));
            Assert.That(saved, Does.Not.Contain("test-assembly-key"), "API key must stay in the secret store");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
