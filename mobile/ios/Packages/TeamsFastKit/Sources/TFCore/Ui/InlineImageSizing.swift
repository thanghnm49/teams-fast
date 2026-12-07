import Foundation

/// How big an inline message image is shown. The placeholder uses the same rule as the finished picture (uniform fit into the
/// bubble's maximum), so a row keeps its height when its image is decoded, evicted from the cache and realized again.
public enum InlineImageSizing {
    public static let defaultPlaceholderHeight: Double = 160

    /// Uniform fit of a picture into `maxWidth` x `maxHeight` (never zero).
    public static func fit(pixelWidth: Int, pixelHeight: Int, maxWidth: Double, maxHeight: Double) -> (width: Double, height: Double) {
        if pixelWidth <= 0 || pixelHeight <= 0 {
            return (maxWidth, min(defaultPlaceholderHeight, maxHeight))
        }
        let scale = min(maxWidth / Double(pixelWidth), maxHeight / Double(pixelHeight))
        return (max(1, (Double(pixelWidth) * scale).rounded()), max(1, (Double(pixelHeight) * scale).rounded()))
    }

    /// Placeholder size: the markup's own width and height win; otherwise the size remembered from an earlier decode; otherwise a default.
    public static func placeholder(
        markupWidth: Int?, markupHeight: Int?, remembered: (width: Int, height: Int)?, maxWidth: Double, maxHeight: Double
    ) -> (width: Double, height: Double) {
        if let w = markupWidth, let h = markupHeight, w > 0, h > 0 {
            let width = min(Double(w), maxWidth)
            return (width, min(Double(h) * width / Double(w), maxHeight))
        }
        if let known = remembered, known.width > 0, known.height > 0 {
            return fit(pixelWidth: known.width, pixelHeight: known.height, maxWidth: maxWidth, maxHeight: maxHeight)
        }
        return (min(markupWidth.map(Double.init) ?? maxWidth, maxWidth), min(defaultPlaceholderHeight, maxHeight))
    }
}
