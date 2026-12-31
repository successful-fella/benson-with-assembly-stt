using Benson.Core.Audio;
using NUnit.Framework;

namespace Benson.Tests;

/// <summary>Wake-word / shortcut sessions must stop after the job so STT is not left open.</summary>
[TestFixture]
public sealed class ListeningSessionPolicyTests
{
    [Test]
    public void IdleUntilWakeOrShortcut()
    {
        Assert.That(ListeningSessionPolicy.Current(isSessionAwake: false), Is.EqualTo(ListeningSessionPolicy.Phase.Idle));
        Assert.That(ListeningSessionPolicy.Current(isSessionAwake: true), Is.EqualTo(ListeningSessionPolicy.Phase.Active));
    }

    [Test]
    public void StopsAfterAFinishedJob()
    {
        Assert.That(ListeningSessionPolicy.EndsActiveListeningAfterJob, Is.True);
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: false), Is.True);
    }

    [Test]
    public void KeepsListeningForChainedNextCommandOrEndCheck()
    {
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: true, isEndCheckRest: false), Is.False);
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: true), Is.False);
    }

    [Test]
    public void SideTalkDoesNotCountAsAJobToClose()
    {
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: true, hasChainedNextCommand: false, isEndCheckRest: false), Is.False);
    }

    [Test]
    public void CancelledOrReplacedRunKeepsListening()
    {
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: false, wasCancelled: true), Is.False);
    }

    [Test]
    public void StaysOnOrPendingAnswerKeepsListening()
    {
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: false, staysOn: true), Is.False);
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: false, shortAnswerOpen: true), Is.False);
        Assert.That(ListeningSessionPolicy.ShouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: false, confirmationPending: true), Is.False);
    }
}
