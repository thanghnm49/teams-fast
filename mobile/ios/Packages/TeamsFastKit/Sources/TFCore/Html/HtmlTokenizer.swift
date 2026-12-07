import Foundation

/// Lightweight HTML element tree produced by `HtmlTreeParser` (port of HtmlNode).
final class HtmlNode {
    /// Lower-case tag name, or nil for text nodes.
    let tag: String?
    /// Decoded text for text nodes.
    let text: String?
    /// Attribute names are stored in lower case.
    var attributes: [String: String] = [:]
    var children: [HtmlNode] = []
    weak var parent: HtmlNode?

    init(tag: String?, text: String? = nil) {
        self.tag = tag
        self.text = text
    }

    func attr(_ name: String) -> String? {
        attributes[name.lowercased()]
    }

    func innerText() -> String {
        var output = ""
        HtmlNode.appendText(self, to: &output)
        return output
    }

    private static func appendText(_ node: HtmlNode, to output: inout String) {
        guard let tag = node.tag else {
            output += node.text ?? ""
            return
        }
        if tag == "br" {
            output += "\n"
        }
        for child in node.children {
            appendText(child, to: &output)
        }
    }
}

/// Tolerant, bounded HTML parser (port of HtmlTreeParser). It never executes anything; it only builds a tree that the sanitizer
/// converts into a whitelisted document. Raw-text elements (script, style, ...) are skipped.
enum HtmlTreeParser {
    static let maxInputLength = 256 * 1024
    static let maxDepth = 48

    private static let voidElements: Set<String> = [
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    ]

    private static let rawTextElements: Set<String> = [
        "script", "style", "textarea", "title", "xmp", "noscript", "iframe", "noembed", "noframes", "template",
    ]

    static func parse(_ html: String) -> HtmlNode {
        let root = HtmlNode(tag: "#root")
        if html.isEmpty { return root }

        var s = Array(html.unicodeScalars)
        if s.count > maxInputLength {
            s = Array(s[0..<maxInputLength])
        }

        var current = root
        var depth = 0
        var i = 0
        var text = String.UnicodeScalarView()

        func flushText() {
            if !text.isEmpty {
                let node = HtmlNode(tag: nil, text: HtmlEntities.decode(String(text)))
                node.parent = current
                current.children.append(node)
                text = String.UnicodeScalarView()
            }
        }

        while i < s.count {
            let c = s[i]
            if c != "<" || i + 1 >= s.count {
                text.append(c)
                i += 1
                continue
            }

            let next = s[i + 1]
            if next == "!" {
                flushText()
                if matches(s, at: i, "<!--") {
                    if let end = find(s, "-->", from: i + 4) {
                        i = end + 3
                    } else {
                        i = s.count
                    }
                } else {
                    if let end = s[(i + 2)...].firstIndex(of: ">") {
                        i = end + 1
                    } else {
                        i = s.count
                    }
                }
                continue
            }

            if next == "/" {
                let nameStart = i + 2
                let nameEnd = scanName(s, nameStart)
                if nameEnd == nameStart {
                    text.append(c)
                    i += 1
                    continue
                }

                flushText()
                let name = string(s, nameStart, nameEnd).lowercased()
                if nameEnd < s.count, let close = s[nameEnd...].firstIndex(of: ">") {
                    i = close + 1
                } else {
                    i = s.count
                }

                // Pop to the matching open element, if any.
                var candidate: HtmlNode? = current
                while let node = candidate, node.tag != "#root" {
                    if node.tag == name {
                        var walker = current
                        while walker !== node {
                            depth -= 1
                            guard let up = walker.parent else { break }
                            walker = up
                        }
                        current = node.parent ?? root
                        depth -= 1
                        break
                    }
                    candidate = node.parent
                }
                continue
            }

            if !isAsciiLetter(next) {
                text.append(c)
                i += 1
                continue
            }

            flushText()
            let tagStart = i + 1
            let tagEnd = scanName(s, tagStart)
            let tag = string(s, tagStart, tagEnd).lowercased()
            let element = HtmlNode(tag: tag)
            var selfClosing = false
            i = parseAttributes(s, tagEnd, element, &selfClosing)

            if rawTextElements.contains(tag) {
                // Skip content entirely (never rendered).
                if let end = find(s, "</" + tag, from: i, ignoreCase: true) {
                    if let gt = s[end...].firstIndex(of: ">") {
                        i = gt + 1
                    } else {
                        i = s.count
                    }
                } else {
                    i = s.count
                }
                continue
            }

            if depth >= maxDepth {
                // Too deep: drop the element but keep parsing its text into the current node.
                continue
            }

            element.parent = current
            current.children.append(element)
            if !selfClosing && !voidElements.contains(tag) {
                current = element
                depth += 1
            }
        }

        flushText()
        return root
    }

    // MARK: Scanning helpers

    private static func isAsciiLetter(_ c: Unicode.Scalar) -> Bool {
        (c.value >= 65 && c.value <= 90) || (c.value >= 97 && c.value <= 122)
    }

    private static func isAsciiLetterOrDigit(_ c: Unicode.Scalar) -> Bool {
        isAsciiLetter(c) || (c.value >= 48 && c.value <= 57)
    }

    private static func scanName(_ s: [Unicode.Scalar], _ start: Int) -> Int {
        var i = start
        while i < s.count, isAsciiLetterOrDigit(s[i]) || s[i] == "-" || s[i] == ":" || s[i] == "_" {
            i += 1
        }
        return i
    }

    private static func string(_ s: [Unicode.Scalar], _ from: Int, _ to: Int) -> String {
        var view = String.UnicodeScalarView()
        if from < to {
            view.append(contentsOf: s[from..<to])
        }
        return String(view)
    }

    private static func lower(_ c: Unicode.Scalar) -> Unicode.Scalar {
        (c.value >= 65 && c.value <= 90) ? Unicode.Scalar(c.value + 32)! : c
    }

    private static func matches(_ s: [Unicode.Scalar], at index: Int, _ pattern: String, ignoreCase: Bool = false) -> Bool {
        let p = Array(pattern.unicodeScalars)
        if index < 0 || index + p.count > s.count { return false }
        for k in 0..<p.count {
            let a = s[index + k]
            let b = p[k]
            if ignoreCase ? lower(a) != lower(b) : a != b { return false }
        }
        return true
    }

    private static func find(_ s: [Unicode.Scalar], _ pattern: String, from: Int, ignoreCase: Bool = false) -> Int? {
        let count = pattern.unicodeScalars.count
        if count == 0 || from < 0 { return nil }
        var i = from
        while i + count <= s.count {
            if matches(s, at: i, pattern, ignoreCase: ignoreCase) { return i }
            i += 1
        }
        return nil
    }

    private static func parseAttributes(_ s: [Unicode.Scalar], _ start: Int, _ element: HtmlNode, _ selfClosing: inout Bool) -> Int {
        var i = start
        selfClosing = false
        while i < s.count {
            while i < s.count, HtmlText.isWhitespace(s[i]) { i += 1 }
            if i >= s.count { return i }
            if s[i] == ">" { return i + 1 }
            if s[i] == "/" {
                selfClosing = true
                i += 1
                continue
            }

            let nameStart = i
            while i < s.count, !HtmlText.isWhitespace(s[i]), s[i] != "=", s[i] != ">", s[i] != "/" {
                i += 1
            }

            let name = string(s, nameStart, i)
            while i < s.count, HtmlText.isWhitespace(s[i]) { i += 1 }

            var value = ""
            if i < s.count, s[i] == "=" {
                i += 1
                while i < s.count, HtmlText.isWhitespace(s[i]) { i += 1 }

                if i < s.count, s[i] == "\"" || s[i] == "'" {
                    let quote = s[i]
                    var end = s.count
                    var k = i + 1
                    while k < s.count {
                        if s[k] == quote {
                            end = k
                            break
                        }
                        k += 1
                    }
                    value = string(s, i + 1, end)
                    i = min(end + 1, s.count)
                } else {
                    let valueStart = i
                    while i < s.count, !HtmlText.isWhitespace(s[i]), s[i] != ">" {
                        i += 1
                    }
                    value = string(s, valueStart, i)
                }
            }

            if !name.isEmpty && element.attributes.count < 32 {
                element.attributes[name.lowercased()] = HtmlEntities.decode(value)
            } else if name.isEmpty {
                i += 1
            }
        }
        return i
    }
}
