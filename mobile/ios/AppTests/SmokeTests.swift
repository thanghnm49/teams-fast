import XCTest
import TFCore

final class SmokeTests: XCTestCase {
    func testCoreVersionIsSet() {
        XCTAssertFalse(TFCore.version.isEmpty)
    }
}
