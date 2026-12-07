import Foundation

/// A small absolute-URI parser and normalizer that reproduces what `System.Uri.AbsoluteUri` gives the desktop code (lower-case scheme
/// and host, default ports dropped, "/" for an empty path, dot segments removed, non-ASCII percent-encoded as UTF-8). Only `http`,
/// `https` and `mailto` are understood; everything else is rejected, which is exactly what UrlPolicy needs. Foundation's `URL`
/// is deliberately not used: it differs between OS versions and would make the shared fixtures flaky.
public struct SafeURI: Equatable, Hashable, Sendable {
    public let scheme: String
    public let userInfo: String?
    public let host: String
    public let port: Int?
    public let absoluteString: String

    public var isDefaultPort: Bool { port == nil }

    public static func parse(_ text: String) -> SafeURI? {
        let scalars = Array(text.unicodeScalars)
        // Scheme.
        var i = 0
        guard i < scalars.count, isLetter(scalars[i]) else { return nil }
        while i < scalars.count, isLetter(scalars[i]) || isDigit(scalars[i]) || scalars[i] == "+" || scalars[i] == "-" || scalars[i] == "." {
            i += 1
        }
        guard i < scalars.count, scalars[i] == ":", i > 0 else { return nil }
        let scheme = String(String.UnicodeScalarView(scalars[0..<i])).lowercased()
        let rest = Array(scalars[(i + 1)...])

        if scheme == "mailto" {
            if rest.isEmpty { return nil }
            return SafeURI(scheme: scheme, userInfo: nil, host: "", port: nil, absoluteString: "mailto:" + escape(rest, allowing: pathAllowed))
        }

        guard scheme == "http" || scheme == "https" else { return nil }
        guard rest.count >= 2, isSlash(rest[0]), isSlash(rest[1]) else { return nil }

        var authorityEnd = 2
        while authorityEnd < rest.count, !isSlash(rest[authorityEnd]), rest[authorityEnd] != "?", rest[authorityEnd] != "#" {
            authorityEnd += 1
        }
        let authority = Array(rest[2..<authorityEnd])
        let remainder = Array(rest[authorityEnd...])

        var hostPort = authority
        var userInfo: String?
        if let at = authority.lastIndex(of: "@") {
            let user = Array(authority[0..<at])
            userInfo = String(String.UnicodeScalarView(user))
            hostPort = Array(authority[(at + 1)...])
        }

        var hostScalars = hostPort
        var port: Int?
        if hostPort.first == "[" {
            guard let close = hostPort.firstIndex(of: "]") else { return nil }
            hostScalars = Array(hostPort[0...close])
            let after = Array(hostPort[(close + 1)...])
            if !after.isEmpty {
                guard after.first == ":" else { return nil }
                guard let parsed = parsePort(Array(after.dropFirst())) else { return nil }
                port = parsed
            }
        } else if let colon = hostPort.lastIndex(of: ":") {
            hostScalars = Array(hostPort[0..<colon])
            let portScalars = Array(hostPort[(colon + 1)...])
            if !portScalars.isEmpty {
                guard let parsed = parsePort(portScalars) else { return nil }
                port = parsed
            }
        }

        guard !hostScalars.isEmpty else { return nil }
        for scalar in hostScalars {
            if scalar.value > 0x7E || scalar.value <= 0x20 { return nil }
            if "<>\"{}|\\^`'".unicodeScalars.contains(scalar) { return nil }
        }
        let host = String(String.UnicodeScalarView(hostScalars)).lowercased()

        if (scheme == "http" && port == 80) || (scheme == "https" && port == 443) {
            port = nil
        }

        // Path, query, fragment.
        var pathScalars: [Unicode.Scalar] = []
        var queryScalars: [Unicode.Scalar]?
        var fragmentScalars: [Unicode.Scalar]?
        var k = 0
        while k < remainder.count, remainder[k] != "?", remainder[k] != "#" {
            pathScalars.append(isSlash(remainder[k]) ? "/" : remainder[k])
            k += 1
        }
        if k < remainder.count, remainder[k] == "?" {
            var q = k + 1
            var query: [Unicode.Scalar] = []
            while q < remainder.count, remainder[q] != "#" {
                query.append(remainder[q])
                q += 1
            }
            queryScalars = query
            k = q
        }
        if k < remainder.count, remainder[k] == "#" {
            fragmentScalars = Array(remainder[(k + 1)...])
        }

        if pathScalars.isEmpty {
            pathScalars = ["/"]
        }
        let path = removeDotSegments(escape(pathScalars, allowing: pathAllowed))

        var result = scheme + "://"
        if let userInfo, !userInfo.isEmpty {
            result += userInfo + "@"
        }
        result += host
        if let port {
            result += ":\(port)"
        }
        result += path
        if let queryScalars {
            result += "?" + escape(queryScalars, allowing: pathAllowed)
        }
        if let fragmentScalars {
            result += "#" + escape(fragmentScalars, allowing: pathAllowed)
        }
        return SafeURI(scheme: scheme, userInfo: userInfo, host: host, port: port, absoluteString: result)
    }

    // MARK: Helpers

    private static func isLetter(_ s: Unicode.Scalar) -> Bool {
        (s.value >= 65 && s.value <= 90) || (s.value >= 97 && s.value <= 122)
    }

    private static func isDigit(_ s: Unicode.Scalar) -> Bool {
        s.value >= 48 && s.value <= 57
    }

    private static func isSlash(_ s: Unicode.Scalar) -> Bool {
        s == "/" || s == "\\"
    }

    private static func parsePort(_ scalars: [Unicode.Scalar]) -> Int? {
        guard !scalars.isEmpty, scalars.count <= 5, scalars.allSatisfy(isDigit) else { return nil }
        guard let value = Int(String(String.UnicodeScalarView(scalars))), value <= 65535 else { return nil }
        return value
    }

    /// Printable ASCII that stays as it is in a path, query or fragment (everything else is percent-encoded).
    private static func pathAllowed(_ s: Unicode.Scalar) -> Bool {
        guard s.value > 0x20, s.value < 0x7F else { return false }
        return !"\"<>\\^`{|}".unicodeScalars.contains(s)
    }

    private static func escape(_ scalars: [Unicode.Scalar], allowing allowed: (Unicode.Scalar) -> Bool) -> String {
        var output = ""
        for scalar in scalars {
            if allowed(scalar) {
                output.unicodeScalars.append(scalar)
            } else {
                for byte in String(Character(scalar)).utf8 {
                    output += String(format: "%%%02X", byte)
                }
            }
        }
        return output
    }

    private static func removeDotSegments(_ path: String) -> String {
        guard path.contains("/.") else { return path }
        var output: [String] = []
        let segments = path.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
        for (index, segment) in segments.enumerated() {
            if index == 0 { continue }
            if segment == "." {
                continue
            } else if segment == ".." {
                if !output.isEmpty { output.removeLast() }
            } else {
                output.append(segment)
            }
        }
        let trailing = segments.last == "." || segments.last == ".."
        var result = "/" + output.joined(separator: "/")
        if trailing && !result.hasSuffix("/") {
            result += "/"
        }
        return result
    }
}
