import XCTest
@testable import Jarvis

final class AssemblyAIRealtimeClientTests: XCTestCase {
    func testBuildURLUsesV3AndRealtimeAgentModel() {
        let url = AssemblyAIRealtime.buildURL(mode: .balanced).absoluteString
        XCTAssertTrue(url.hasPrefix("wss://streaming.assemblyai.com/v3/ws?"))
        XCTAssertTrue(url.contains("speech_model=assemblyai-stt-3-7-realtime-agent"))
        XCTAssertTrue(url.contains("sample_rate=16000"))
        XCTAssertTrue(url.contains("mode=balanced"))
        XCTAssertTrue(url.contains("language_detection=true"))
        XCTAssertFalse(url.contains("language_codes"))
        XCTAssertFalse(url.contains("/v2/realtime"))
    }

    func testParseEvents() {
        let begin = AssemblyAIRealtime.parseEvent(#"{"type":"Begin","id":"abc"}"#)
        XCTAssertEqual(begin?.kind, .begin)
        XCTAssertEqual(begin?.sessionId, "abc")

        let turn = AssemblyAIRealtime.parseEvent(
            #"{"type":"Turn","transcript":"open calendar","end_of_turn":true,"language_code":"es"}"#)
        XCTAssertEqual(turn?.kind, .turn)
        XCTAssertEqual(turn?.transcript, "open calendar")
        XCTAssertEqual(turn?.endOfTurn, true)
        XCTAssertEqual(turn?.languageCode, "es")

        let term = AssemblyAIRealtime.parseEvent(#"{"type":"Termination"}"#)
        XCTAssertEqual(term?.kind, .termination)
    }

    func testTranscriptionModeIncludesAssemblyAI() {
        XCTAssertEqual(TranscriptionMode.assemblyAI.title, "AssemblyAI STT 3.7 Realtime Agent")
        XCTAssertTrue(TranscriptionMode.assemblyAI.sendsAudio)
        XCTAssertEqual(TranscriptionMode(saved: "assemblyai"), .assemblyAI)
        XCTAssertEqual(AssemblyAIRealtime.Mode(rawValue: "balanced"), .balanced)
    }
}
