import Foundation
import XCTest

/// Loads the shared test vectors in `mobile/fixtures` (generated from the desktop C# logic; never edited here).
enum SharedFixtures {
    /// <repo>/mobile/fixtures, resolved from this file: .../mobile/ios/Packages/TeamsFastKit/Tests/TeamsFastKitTests/SharedFixtures.swift
    static var directory: URL {
        var url = URL(fileURLWithPath: #filePath)
        for _ in 0..<6 { url.deleteLastPathComponent() }
        return url.appendingPathComponent("fixtures", isDirectory: true)
    }

    struct Case {
        let name: String
        let input: [String: Any]
        let expected: [String: Any]
    }

    static func cases(_ area: String) throws -> [Case] {
        let url = directory.appendingPathComponent("\(area).json")
        guard FileManager.default.fileExists(atPath: url.path) else {
            throw XCTSkip("Fixture \(area).json not found at \(url.path)")
        }
        let data = try Data(contentsOf: url)
        let root = try XCTUnwrap(try JSONSerialization.jsonObject(with: data) as? [String: Any])
        let raw = try XCTUnwrap(root["cases"] as? [[String: Any]])
        return raw.map { item in
            Case(
                name: item["name"] as? String ?? "?",
                input: item["input"] as? [String: Any] ?? [:],
                expected: item["expected"] as? [String: Any] ?? [:])
        }
    }

    /// Canonical text of a JSON value (sorted keys), so two values compare as strings and a failure shows both.
    static func canonical(_ value: Any) -> String {
        let wrapped: Any = (value is [String: Any] || value is [Any]) ? value : [value]
        guard JSONSerialization.isValidJSONObject(wrapped),
              let data = try? JSONSerialization.data(withJSONObject: wrapped, options: [.sortedKeys]),
              let text = String(data: data, encoding: .utf8) else {
            return "\(value)"
        }
        return text
    }

    static func optionalString(_ value: Any?) -> String? {
        value is NSNull ? nil : value as? String
    }
}
