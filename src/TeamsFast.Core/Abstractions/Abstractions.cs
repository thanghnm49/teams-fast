namespace TeamsFast.Core.Abstractions;

/// <summary>Supplies Microsoft Graph access tokens for the current account.</summary>
public interface IAccessTokenProvider
{
    /// <param name="claims">Decoded claims challenge JSON returned by Graph in <c>WWW-Authenticate</c>, if any.</param>
    /// <param name="forceRefresh">Bypass the access-token cache (used after a 401 without claims).</param>
    /// <exception cref="AuthenticationRequiredException">Silent acquisition failed; user interaction is needed.</exception>
    Task<string> GetAccessTokenAsync(string? claims, bool forceRefresh, CancellationToken cancellationToken);
}

/// <summary>Thrown when a token cannot be obtained without user interaction (expired/revoked refresh token, MFA, CA, claims challenge).</summary>
public sealed class AuthenticationRequiredException : Exception
{
    public AuthenticationRequiredException(string message, string? claims = null, Exception? inner = null)
        : base(message, inner)
    {
        Claims = claims;
    }

    public AuthenticationRequiredException()
        : this("Authentication required.")
    {
    }

    public AuthenticationRequiredException(string message)
        : this(message, null, null)
    {
    }

    public AuthenticationRequiredException(string message, Exception inner)
        : this(message, null, inner)
    {
    }

    /// <summary>Claims challenge to pass to the interactive request.</summary>
    public string? Claims { get; }
}

/// <summary>Symmetric protection for data written to the local cache.</summary>
public interface ICacheProtector
{
    byte[] Protect(ReadOnlySpan<byte> plaintext);

    byte[] Unprotect(ReadOnlySpan<byte> protectedData);
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
