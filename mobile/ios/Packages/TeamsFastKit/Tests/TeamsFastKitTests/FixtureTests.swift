import Foundation
import XCTest
import TFCore

final class FixtureTests: XCTestCase {
    /// <repo>/mobile/fixtures, resolved from this file: .../mobile/ios/Packages/TeamsFastKit/Tests/TeamsFastKitTests/FixtureTests.swift
    private var fixturesDirectory: URL {
        var url = URL(fileURLWithPath: #filePath)
        for _ in 0..<6 { url.deleteLastPathComponent() }
        return url.appendingPathComponent("fixtures", isDirectory: true)
    }

    func testCoreVersionIsSet() {
        XCTAssertFalse(TFCore.version.isEmpty)
    }

    func testAllFixturesParseAndHaveCases() throws {
        let dir = fixturesDirectory
        let names = (try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? []
        let files = names.filter { $0.hasSuffix(".json") }.sorted()
        if files.isEmpty {
            throw XCTSkip("No fixtures in \(dir.path)")
        }
        for name in files {
            let data = try Data(contentsOf: dir.appendingPathComponent(name))
            let root = try JSONSerialization.jsonObject(with: data)
            guard let object = root as? [String: Any] else {
                XCTFail("\(name): root is not an object")
                continue
            }
            XCTAssertNotNil(object["area"] as? String, "\(name): missing area")
            guard let cases = object["cases"] as? [Any] else {
                XCTFail("\(name): missing cases array")
                continue
            }
            XCTAssertFalse(cases.isEmpty, "\(name): no cases")
        }
    }
}
