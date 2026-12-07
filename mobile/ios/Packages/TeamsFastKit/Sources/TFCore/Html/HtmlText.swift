import Foundation

/// String helpers that work on Unicode scalars, so "\r\n" is two elements (Swift's `Character` would merge it) and the
/// results match the C# `char`-based desktop code for everything outside the astral planes.
enum HtmlText {
    static func isWhitespace(_ scalar: Unicode.Scalar) -> Bool {
        scalar.properties.isWhitespace
    }

    static func isBlank(_ text: String) -> Bool {
        text.unicodeScalars.allSatisfy(isWhitespace)
    }

    static func trimmed(_ text: String) -> String {
        trim(text, start: true, end: true, where: isWhitespace)
    }

    static func trimStart(_ text: String) -> String {
        trim(text, start: true, end: false, where: isWhitespace)
    }

    static func trimEnd(_ text: String) -> String {
        trim(text, start: false, end: true, where: isWhitespace)
    }

    static func trim(_ text: String, characters: Set<Unicode.Scalar>) -> String {
        trim(text, start: true, end: true, where: { characters.contains($0) })
    }

    static func trim(_ text: String, start: Bool, end: Bool, where predicate: (Unicode.Scalar) -> Bool) -> String {
        let scalars = Array(text.unicodeScalars)
        var lower = 0
        var upper = scalars.count
        if start {
            while lower < upper, predicate(scalars[lower]) { lower += 1 }
        }
        if end {
            while upper > lower, predicate(scalars[upper - 1]) { upper -= 1 }
        }
        var view = String.UnicodeScalarView()
        view.append(contentsOf: scalars[lower..<upper])
        return String(view)
    }

    /// Runs of whitespace other than a plain space collapse to one space; plain spaces stay as they are (port of CollapseWhitespace).
    static func collapseWhitespace(_ text: String) -> String {
        var output = String.UnicodeScalarView()
        var inRun = false
        for scalar in text.unicodeScalars {
            if isWhitespace(scalar) && scalar != " " {
                if !inRun {
                    output.append(" ")
                }
                inRun = true
            } else {
                output.append(scalar)
                inRun = false
            }
        }
        return String(output)
    }

    /// `WebUtility.HtmlEncode` as .NET Core does it: `& < > " '`, Latin-1 supplement and astral characters as numeric entities.
    static func htmlEncode(_ text: String) -> String {
        var output = String.UnicodeScalarView()
        func append(_ string: String) {
            output.append(contentsOf: string.unicodeScalars)
        }
        for scalar in text.unicodeScalars {
            switch scalar {
            case "&": append("&amp;")
            case "<": append("&lt;")
            case ">": append("&gt;")
            case "\"": append("&quot;")
            case "'": append("&#39;")
            default:
                if (scalar.value >= 160 && scalar.value < 256) || scalar.value > 0xFFFF {
                    append("&#\(scalar.value);")
                } else {
                    output.append(scalar)
                }
            }
        }
        return String(output)
    }
}

/// HTML entity decoding (`WebUtility.HtmlDecode`): named entities of the common set and numeric references, only with the closing ';'.
enum HtmlEntities {
    static let named: [String: UInt32] = [
        "amp": 38, "lt": 60, "gt": 62, "quot": 34, "apos": 39, "nbsp": 160, "iexcl": 161, "cent": 162, "pound": 163, "curren": 164,
        "yen": 165, "brvbar": 166, "sect": 167, "uml": 168, "copy": 169, "ordf": 170, "laquo": 171, "not": 172, "shy": 173, "reg": 174,
        "macr": 175, "deg": 176, "plusmn": 177, "sup2": 178, "sup3": 179, "acute": 180, "micro": 181, "para": 182, "middot": 183,
        "cedil": 184, "sup1": 185, "ordm": 186, "raquo": 187, "frac14": 188, "frac12": 189, "frac34": 190, "iquest": 191,
        "times": 215, "divide": 247, "ndash": 8211, "mdash": 8212, "lsquo": 8216, "rsquo": 8217, "sbquo": 8218, "ldquo": 8220,
        "rdquo": 8221, "bdquo": 8222, "dagger": 8224, "Dagger": 8225, "bull": 8226, "hellip": 8230, "permil": 8240, "prime": 8242,
        "Prime": 8243, "lsaquo": 8249, "rsaquo": 8250, "euro": 8364, "trade": 8482, "larr": 8592, "uarr": 8593, "rarr": 8594,
        "darr": 8595, "harr": 8596, "hearts": 9829, "spades": 9824, "clubs": 9827, "diams": 9830, "ensp": 8194, "emsp": 8195,
        "thinsp": 8201, "zwnj": 8204, "zwj": 8205, "lrm": 8206, "rlm": 8207, "infin": 8734, "ne": 8800, "le": 8804, "ge": 8805,
    ]

    static func decode(_ text: String) -> String {
        guard text.unicodeScalars.contains("&") else { return text }
        let scalars = Array(text.unicodeScalars)
        var output = String.UnicodeScalarView()
        var i = 0
        while i < scalars.count {
            let scalar = scalars[i]
            if scalar == "&" {
                var j = i + 1
                var close = -1
                while j < scalars.count, j - i <= 12 {
                    if scalars[j] == ";" {
                        close = j
                        break
                    }
                    if scalars[j] == "&" || scalars[j] == "<" || HtmlText.isWhitespace(scalars[j]) { break }
                    j += 1
                }
                if close > i + 1 {
                    var body = String.UnicodeScalarView()
                    body.append(contentsOf: scalars[(i + 1)..<close])
                    if let resolved = resolve(String(body)) {
                        output.append(resolved)
                        i = close + 1
                        continue
                    }
                }
            }
            output.append(scalar)
            i += 1
        }
        return String(output)
    }

    private static func resolve(_ entity: String) -> Unicode.Scalar? {
        if entity.hasPrefix("#") {
            let digits = entity.dropFirst()
            let value: UInt32?
            if digits.hasPrefix("x") || digits.hasPrefix("X") {
                value = UInt32(digits.dropFirst(), radix: 16)
            } else {
                value = UInt32(digits, radix: 10)
            }
            if let value, let scalar = Unicode.Scalar(value) { return scalar }
            return nil
        }
        if let value = named[entity] { return Unicode.Scalar(value) }
        return nil
    }
}
