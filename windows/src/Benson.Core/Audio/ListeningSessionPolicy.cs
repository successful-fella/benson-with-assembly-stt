namespace Benson.Core.Audio;

/// <summary>
/// When Benson actively listens for a voice command, and when that session must end.
///
/// Idle: only local wake-word detection runs (no cloud STT). Active listening starts when the user says the
/// wake word or presses the talk shortcut, and ends automatically once the command/job finishes so STT does
/// not stay open and burn API credits. Typed text does not depend on this.
/// </summary>
public static class ListeningSessionPolicy
{
    public enum Phase
    {
        /// <summary>Waiting for "Hey Benson" or the talk shortcut. Local wake detection only.</summary>
        Idle,
        /// <summary>Wake word or shortcut started a session; voice commands are accepted.</summary>
        Active,
    }

    /// <summary>Active listening is on while the session is awake.</summary>
    public static Phase Current(bool isSessionAwake) =>
        isSessionAwake ? Phase.Active : Phase.Idle;

    /// <summary>
    /// After a voice-started job finishes, active listening should stop (return to idle) unless the run was
    /// cancelled/replaced, another command is already chained, the run was only side talk, this is the brief
    /// end-check rest, the user turned Benson on to stay listening, a short-answer window is open, or a
    /// confirmation is pending.
    /// </summary>
    public static bool ShouldStopAfterJob(
        bool wasSideTalk,
        bool hasChainedNextCommand,
        bool isEndCheckRest,
        bool staysOn = false,
        bool shortAnswerOpen = false,
        bool confirmationPending = false,
        bool wasCancelled = false) =>
        !wasCancelled
        && !wasSideTalk
        && !hasChainedNextCommand
        && !isEndCheckRest
        && !staysOn
        && !shortAnswerOpen
        && !confirmationPending;

    /// <summary>
    /// True when a finished job should close the open-mic / cloud STT session right away instead of
    /// keeping the open-mic window running for <c>OpenMicMinutes</c>.
    /// </summary>
    public static bool EndsActiveListeningAfterJob => true;
}
