package com.teamsfast.core.ui

import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * How big an inline message image is shown. The placeholder uses the same rule as the finished picture (uniform fit into the bubble's
 * maximum), so a row keeps its height when its image is decoded, evicted from the cache and realized again.
 */
object InlineImageSizing {
    const val DEFAULT_PLACEHOLDER_HEIGHT = 160.0

    data class Size(val width: Double, val height: Double)

    fun fit(pixelWidth: Int, pixelHeight: Int, maxWidth: Double, maxHeight: Double): Size {
        if (pixelWidth <= 0 || pixelHeight <= 0) return Size(maxWidth, min(DEFAULT_PLACEHOLDER_HEIGHT, maxHeight))
        val scale = min(maxWidth / pixelWidth, maxHeight / pixelHeight)
        return Size(max(1.0, (pixelWidth * scale).roundToInt().toDouble()), max(1.0, (pixelHeight * scale).roundToInt().toDouble()))
    }

    /** Placeholder size: the markup's own width and height win; otherwise the size remembered from an earlier decode; otherwise a default. */
    fun placeholder(markupWidth: Int?, markupHeight: Int?, remembered: Pair<Int, Int>?, maxWidth: Double, maxHeight: Double): Size {
        if (markupWidth != null && markupHeight != null && markupWidth > 0 && markupHeight > 0) {
            val width = min(markupWidth.toDouble(), maxWidth)
            return Size(width, min(markupHeight * width / markupWidth, maxHeight))
        }
        if (remembered != null && remembered.first > 0 && remembered.second > 0) {
            return fit(remembered.first, remembered.second, maxWidth, maxHeight)
        }
        return Size(min(markupWidth?.toDouble() ?: maxWidth, maxWidth), min(DEFAULT_PLACEHOLDER_HEIGHT, maxHeight))
    }
}
