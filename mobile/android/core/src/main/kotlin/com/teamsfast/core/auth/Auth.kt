package com.teamsfast.core.auth

/** Supplies Microsoft Graph access tokens for the current account. */
interface AccessTokenProvider {
    /**
     * @param claims decoded claims challenge JSON returned by Graph in `WWW-Authenticate`, if any.
     * @param forceRefresh bypass the access-token cache (used after a 401 without claims).
     * @throws AuthenticationRequiredException silent acquisition failed; user interaction is needed.
     */
    suspend fun getAccessToken(claims: String?, forceRefresh: Boolean): String
}

/** A token cannot be obtained without user interaction (expired/revoked refresh token, MFA, Conditional Access, claims challenge). */
class AuthenticationRequiredException(
    message: String = "Authentication required.",
    /** Decoded claims challenge to pass to the interactive request. */
    val claims: String? = null,
    cause: Throwable? = null,
) : Exception(message, cause)
