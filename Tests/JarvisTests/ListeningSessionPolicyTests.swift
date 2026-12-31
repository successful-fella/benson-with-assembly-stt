import XCTest
@testable import Jarvis

final class ListeningSessionPolicyTests: XCTestCase {
    func testIdleUntilWakeOrShortcut() {
        XCTAssertEqual(ListeningSessionPolicy.current(isSessionAwake: false), .idle)
        XCTAssertEqual(ListeningSessionPolicy.current(isSessionAwake: true), .active)
    }

    func testStopsAfterAFinishedJob() {
        XCTAssertTrue(ListeningSessionPolicy.endsActiveListeningAfterJob)
        XCTAssertTrue(ListeningSessionPolicy.shouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: false))
    }

    func testKeepsListeningForChainedNextOrEndCheck() {
        XCTAssertFalse(ListeningSessionPolicy.shouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: true, isEndCheckRest: false))
        XCTAssertFalse(ListeningSessionPolicy.shouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: true))
        XCTAssertFalse(ListeningSessionPolicy.shouldStopAfterJob(
            wasSideTalk: true, hasChainedNextCommand: false, isEndCheckRest: false))
        XCTAssertFalse(ListeningSessionPolicy.shouldStopAfterJob(
            wasSideTalk: false, hasChainedNextCommand: false, isEndCheckRest: false, wasCancelled: true))
    }
}
