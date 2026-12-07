import Foundation

/// A Graph call failed (port of GraphServiceException). The message comes from Graph's error object; request bodies, tokens and
/// message content are never part of it.
public struct GraphServiceError: Error, Equatable, Sendable, LocalizedError {
    public let statusCode: Int
    public let code: String?
    public let message: String
    public let requestId: String?
    public let retryAfter: TimeInterval?

    public init(statusCode: Int, code: String? = nil, message: String, requestId: String? = nil, retryAfter: TimeInterval? = nil) {
        self.statusCode = statusCode
        self.code = code
        self.message = message
        self.requestId = requestId
        self.retryAfter = retryAfter
    }

    public var isNotFound: Bool { statusCode == 404 }
    public var isForbidden: Bool { statusCode == 403 }
    public var isThrottled: Bool { statusCode == 429 }
    public var isTransient: Bool { RetryPolicy.isTransient(status: statusCode) }

    public var errorDescription: String? { message }
}

/// Exponential backoff with jitter that honours Retry-After (port of RetryPolicy). Pure and testable.
public struct RetryPolicy: Sendable, Equatable {
    public var maxAttempts: Int
    public var baseDelay: TimeInterval
    public var maxDelay: TimeInterval
    public var maxRetryAfter: TimeInterval

    public init(maxAttempts: Int = 5, baseDelay: TimeInterval = 1, maxDelay: TimeInterval = 60, maxRetryAfter: TimeInterval = 300) {
        self.maxAttempts = maxAttempts
        self.baseDelay = baseDelay
        self.maxDelay = maxDelay
        self.maxRetryAfter = maxRetryAfter
    }

    /// "Equal jitter": half fixed, half random, in [d/2, d]. `randomUnit` is in [0, 1).
    public func computeBackoff(attempt: Int, randomUnit: Double) -> TimeInterval {
        let clamped = min(max(attempt, 0), 20)
        let exp = min(maxDelay, baseDelay * pow(2.0, Double(clamped)))
        let half = exp / 2
        return half + min(max(randomUnit, 0), 1) * half
    }

    /// Retry-After as delta seconds or HTTP date, never negative, capped at `maxRetryAfter`.
    public func retryAfter(headers: [String: String], now: Date) -> TimeInterval? {
        guard let raw = headers.first(where: { $0.key.lowercased() == "retry-after" })?.value else { return nil }
        let text = raw.trimmingCharacters(in: .whitespaces)
        var delay: TimeInterval?
        if let seconds = Double(text) {
            delay = seconds
        } else {
            let formatter = DateFormatter()
            formatter.locale = Locale(identifier: "en_US_POSIX")
            formatter.timeZone = TimeZone(identifier: "GMT")
            formatter.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
            if let date = formatter.date(from: text) {
                delay = date.timeIntervalSince(now)
            }
        }
        guard var value = delay else { return nil }
        if value < 0 { value = 0 }
        return min(value, maxRetryAfter)
    }

    public static func isTransient(status: Int) -> Bool {
        status == 429 || status == 503 || status == 504 || status == 502 || status == 500
    }

    /// Non-idempotent requests are only retried when the server rejected the call before processing it.
    public static func isSafeToRetry(method: String, status: Int) -> Bool {
        let idempotent = ["GET", "HEAD", "PUT", "DELETE", "OPTIONS"].contains(method.uppercased())
        return idempotent ? isTransient(status: status) : (status == 429 || status == 503)
    }
}
