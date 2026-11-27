using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;

namespace TeamsFast.Graph.Http;

/// <summary>Exponential backoff with jitter, honoring Retry-After. Pure and testable.</summary>
public sealed class RetryPolicy
{
    public int MaxAttempts { get; init; } = 5;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>"Equal jitter": half fixed, half random, in [d/2, d].</summary>
    public TimeSpan ComputeBackoff(int attempt, Random? random = null)
    {
        random ??= Random.Shared;
        var exp = Math.Min(MaxDelay.TotalMilliseconds, BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Clamp(attempt, 0, 20)));
        var half = exp / 2;
        return TimeSpan.FromMilliseconds(half + (random.NextDouble() * half));
    }

    public TimeSpan? GetRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var ra = response.Headers.RetryAfter;
        TimeSpan? delay = null;
        if (ra?.Delta is { } d)
        {
            delay = d;
        }
        else if (ra?.Date is { } date)
        {
            delay = date - now;
        }

        if (delay is null)
        {
            return null;
        }

        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        return delay > MaxRetryAfter ? MaxRetryAfter : delay;
    }

    public static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.BadGateway
            or HttpStatusCode.InternalServerError;

    /// <summary>For non-idempotent requests only retry when the server explicitly rejected the call before processing it.</summary>
    public static bool IsSafeToRetry(HttpMethod method, HttpStatusCode status)
    {
        var idempotent = method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Put
            || method == HttpMethod.Delete || method == HttpMethod.Options;
        return idempotent
            ? IsTransient(status)
            : status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
    }
}

/// <summary>Raised when Graph throttles; lets the UI show a "throttled" indicator.</summary>
public interface IThrottlingObserver
{
    void OnThrottled(TimeSpan delay);
}

/// <summary>Retries transient failures and throttling with Retry-After/backoff.</summary>
public sealed class GraphRetryHandler(RetryPolicy policy, ILogger logger, IThrottlingObserver? observer = null, TimeProvider? time = null)
    : DelegatingHandler
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is not null)
        {
            await request.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (attempt + 1 < policy.MaxAttempts && request.Method == HttpMethod.Get)
            {
                var d = policy.ComputeBackoff(attempt);
                logger.LogDebug("Graph GET network error ({Error}); retry {Attempt} in {Delay}ms", ex.HttpRequestError, attempt + 1, (int)d.TotalMilliseconds);
                await Task.Delay(d, _time, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (attempt + 1 >= policy.MaxAttempts || !RetryPolicy.IsSafeToRetry(request.Method, response.StatusCode))
            {
                return response;
            }

            var delay = policy.GetRetryAfter(response, _time.GetUtcNow()) ?? policy.ComputeBackoff(attempt);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                observer?.OnThrottled(delay);
            }

            logger.LogInformation("Graph {Status} for {Method} {Path}; retry {Attempt} in {Delay}ms",
                (int)response.StatusCode, request.Method, LogSafe.Path(request.RequestUri), attempt + 1, (int)delay.TotalMilliseconds);
            response.Dispose();
            await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Attaches bearer tokens (Graph host only) and handles 401 / CAE claims challenges.</summary>
public sealed partial class GraphAuthHandler(IAccessTokenProvider tokens) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is null || !UrlPolicy.IsGraphUri(request.RequestUri))
        {
            // Never send the user's token to any other host.
            request.Headers.Authorization = null;
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var token = await tokens.GetAccessTokenAsync(null, false, cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        var claims = ExtractClaims(response.Headers.WwwAuthenticate);
        response.Dispose();

        // With claims: MSAL attempts silent acquisition with the claims; if the IdP needs the user,
        // AuthenticationRequiredException (carrying the claims) propagates to the UI for an interactive prompt.
        token = await tokens.GetAccessTokenAsync(claims, claims is null, cancellationToken).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var retry = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (retry.StatusCode == HttpStatusCode.Unauthorized)
        {
            var claims2 = ExtractClaims(retry.Headers.WwwAuthenticate) ?? claims;
            retry.Dispose();
            throw new AuthenticationRequiredException("Microsoft Graph rejected the access token.", claims2, null);
        }

        return retry;
    }

    /// <summary>Extracts and base64-decodes the <c>claims</c> parameter of a Bearer challenge (CAE / Conditional Access).</summary>
    public static string? ExtractClaims(HttpHeaderValueCollection<AuthenticationHeaderValue> challenges)
    {
        foreach (var c in challenges)
        {
            if (!string.Equals(c.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || c.Parameter is null)
            {
                continue;
            }

            var m = ClaimsRegex().Match(c.Parameter);
            if (!m.Success)
            {
                continue;
            }

            var raw = m.Groups[1].Value;
            try
            {
                var padded = raw.Replace('-', '+').Replace('_', '/');
                padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
                return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            }
            catch (FormatException)
            {
                return raw.TrimStart().StartsWith('{') ? raw : null;
            }
        }

        return null;
    }

    [GeneratedRegex("claims=\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ClaimsRegex();
}

/// <summary>Helpers that keep identifiers and content out of logs.</summary>
public static class LogSafe
{
    /// <summary>Path without query string (queries may contain search terms); ids are replaced with placeholders.</summary>
    public static string Path(Uri? uri)
    {
        if (uri is null)
        {
            return "(none)";
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Length > 24 || s.Contains(':', StringComparison.Ordinal) || s.Contains('@', StringComparison.Ordinal) || Guid.TryParse(s, out _) ? "{id}" : s);
        return "/" + string.Join('/', segments);
    }
}
