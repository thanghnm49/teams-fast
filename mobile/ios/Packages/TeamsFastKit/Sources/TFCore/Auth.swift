import Foundation

/// Supplies Microsoft Graph access tokens for one account (port of IAccessTokenProvider).
public protocol AccessTokenProvider: Sendable {
    /// - Parameters:
    ///   - claims: decoded claims challenge JSON returned by Graph in `WWW-Authenticate`, if any.
    ///   - forceRefresh: bypass the access-token cache (used after a 401 without claims).
    /// - Throws: `AuthenticationRequiredError` when silent acquisition failed and the user must interact.
    func accessToken(claims: String?, forceRefresh: Bool) async throws -> String
}

/// A token cannot be obtained without user interaction (expired or revoked refresh token, MFA, Conditional Access, claims challenge).
public struct AuthenticationRequiredError: Error, Equatable, Sendable, LocalizedError {
    /// Claims challenge to pass to the interactive request.
    public let claims: String?
    public let message: String

    public init(claims: String? = nil, message: String = "Authentication required.") {
        self.claims = claims
        self.message = message
    }

    public var errorDescription: String? { message }
}
