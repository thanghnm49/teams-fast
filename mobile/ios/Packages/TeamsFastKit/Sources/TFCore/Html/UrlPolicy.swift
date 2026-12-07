import Foundation

/// URL validation for links, images and Graph pagination links (port of UrlPolicy.cs).
public enum UrlPolicy {
    public static let graphHost = "graph.microsoft.com"

    public struct UrlMatch: Equatable, Sendable {
        /// UTF-16 offset of the match in the searched text (the same unit the desktop code uses).
        public let index: Int
        public let text: String
        public let uri: SafeURI
    }

    /// Links: absolute http, https or mailto only. No javascript:, data:, file:, relative or credentialed URLs.
    public static func safeLink(_ href: String?) -> SafeURI? {
        guard let href, !HtmlText.isBlank(href), href.utf16.count <= 4096 else { return nil }
        guard let parsed = SafeURI.parse(HtmlText.trimmed(href)) else { return nil }
        if parsed.scheme == "mailto" {
            return parsed
        }
        if parsed.scheme == "https" || parsed.scheme == "http", (parsed.userInfo ?? "").isEmpty, !parsed.host.isEmpty {
            return parsed
        }
        return nil
    }

    /// Images: https only. Graph hosted content is fetched with the user's token; other hosts anonymously.
    public static func imageSource(_ src: String?) -> (uri: SafeURI, requiresAuthentication: Bool)? {
        guard let src, !HtmlText.isBlank(src), src.utf16.count <= 4096,
              let parsed = SafeURI.parse(HtmlText.trimmed(src)),
              parsed.scheme == "https",
              (parsed.userInfo ?? "").isEmpty else { return nil }
        return (parsed, isGraphUri(parsed))
    }

    /// True for https://graph.microsoft.com/... (default port). Decides whether a bearer token may be attached.
    public static func isGraphUri(_ uri: SafeURI) -> Bool {
        uri.scheme == "https" && uri.isDefaultPort && uri.host == graphHost && (uri.userInfo ?? "").isEmpty
    }

    private static let urlRegex: NSRegularExpression? = try? NSRegularExpression(
        pattern: #"\b(?:https?://|www\.)[^\s<>"]+"#, options: [.caseInsensitive])

    private static let trailing: Set<Unicode.Scalar> = [".", ",", ";", ":", "!", "?", ")", "]", "'", "\""]

    public static func findUrls(_ text: String) -> [UrlMatch] {
        if text.isEmpty { return [] }
        let lowered = text.lowercased()
        if !lowered.contains("http") && !lowered.contains("www.") { return [] }
        guard let regex = urlRegex else { return [] }

        let ns = text as NSString
        var result: [UrlMatch] = []
        for match in regex.matches(in: text, options: [], range: NSRange(location: 0, length: ns.length)) {
            let raw = ns.substring(with: match.range)
            let value = trimTrailing(raw)
            let candidate = value.lowercased().hasPrefix("www.") ? "https://" + value : value
            if let uri = safeLink(candidate) {
                result.append(UrlMatch(index: match.range.location, text: value, uri: uri))
            }
        }
        return result
    }

    private static func trimTrailing(_ text: String) -> String {
        var scalars = Array(text.unicodeScalars)
        while let last = scalars.last, trailing.contains(last) {
            scalars.removeLast()
        }
        var view = String.UnicodeScalarView()
        view.append(contentsOf: scalars)
        return String(view)
    }

    private static let reservedNames: Set<String> = [
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ]

    /// Restricts filenames for downloads: strips path components and invalid characters, blocks reserved device names.
    public static func sanitizeFileName(_ name: String?) -> String {
        var scalars = Array((name ?? "").unicodeScalars)
        if let separator = scalars.lastIndex(where: { $0 == "/" || $0 == "\\" }) {
            scalars = Array(scalars[(separator + 1)...])
        }

        let invalid: Set<Unicode.Scalar> = ["<", ">", ":", "\"", "/", "\\", "|", "?", "*"]
        var cleaned = String.UnicodeScalarView()
        for scalar in scalars {
            cleaned.append((scalar.value < 32 || invalid.contains(scalar)) ? "_" : scalar)
        }

        var n = HtmlText.trimmed(String(cleaned))
        n = HtmlText.trim(n, start: false, end: true, where: { $0 == "." || $0 == " " })

        // Path.GetFileNameWithoutExtension: everything before the last '.'.
        let stemSource: String
        if let dot = n.lastIndex(of: ".") {
            stemSource = String(n[n.startIndex..<dot])
        } else {
            stemSource = n
        }
        if n.isEmpty || reservedNames.contains(stemSource.uppercased()) {
            n = "_" + n
        }
        return n.count > 200 ? String(n.prefix(200)) : n
    }
}
