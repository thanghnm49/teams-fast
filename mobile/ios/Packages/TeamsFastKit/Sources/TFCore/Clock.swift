import Foundation

/// Time source that tests can replace. Named `TFClock` so it never clashes with Swift's own `Clock` protocol.
public protocol TFClock: Sendable {
    var now: Date { get }
}

public struct SystemClock: TFClock {
    public init() {}

    public var now: Date { Date() }
}
