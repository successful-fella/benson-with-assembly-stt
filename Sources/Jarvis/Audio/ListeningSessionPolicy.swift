import Foundation

/// When Benson actively listens for a voice command, and when that session must end.
///
/// Idle: only local wake-word detection runs (no cloud STT). Active listening starts when the user says the
/// wake word or presses the talk shortcut, and ends automatically once the command/job finishes so STT does
/// not stay open and burn API credits. Typed text does not depend on this.
enum ListeningSessionPolicy {
    enum Phase {
        /// Waiting for "Hey Benson" or the talk shortcut. Local wake detection only.
        case idle
        /// Wake word or shortcut started a session; voice commands are accepted.
        case active
    }

    static func current(isSessionAwake: Bool) -> Phase {
        isSessionAwake ? .active : .idle
    }

    /// After a voice-started job finishes, active listening should stop unless the run was cancelled/replaced,
    /// another command is chained, the run was only side talk, this is the brief end-check rest, the user
    /// turned Benson on to stay listening, a short-answer window is open, or a confirmation is pending.
    static func shouldStopAfterJob(
        wasSideTalk: Bool,
        hasChainedNextCommand: Bool,
        isEndCheckRest: Bool,
        staysOn: Bool = false,
        shortAnswerOpen: Bool = false,
        confirmationPending: Bool = false,
        wasCancelled: Bool = false
    ) -> Bool {
        !wasCancelled
            && !wasSideTalk
            && !hasChainedNextCommand
            && !isEndCheckRest
            && !staysOn
            && !shortAnswerOpen
            && !confirmationPending
    }

    /// Finished jobs close active listening instead of keeping the open-mic window running.
    static let endsActiveListeningAfterJob = true
}
