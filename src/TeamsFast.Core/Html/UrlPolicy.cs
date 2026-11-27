using System.Text.RegularExpressions;

namespace TeamsFast.Core.Html;

/// <summary>URL validation for links, images and Graph pagination links.</summary>
public static partial class UrlPolicy
{
    public const string GraphHost = "graph.microsoft.com";

    public readonly record struct UrlMatch(int Index, string Text, Uri Uri);

    /// <summary>Links: absolute http, https or mailto only. No javascript:, data:, file:, relative or credentialed URLs.</summary>
    public static bool TryGetSafeLink(string? href, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(href) || href.Length > 4096)
        {
            return false;
        }

        if (!Uri.TryCreate(href.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (parsed.Scheme == Uri.UriSchemeMailto)
        {
            uri = parsed;
            return true;
        }

        if ((parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp)
            && string.IsNullOrEmpty(parsed.UserInfo) && !string.IsNullOrEmpty(parsed.Host))
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    /// <summary>Images: https only. Graph hosted content is fetched with the user's token; other hosts anonymously.</summary>
    public static bool TryGetImageSource(string? src, out Uri uri, out bool requiresAuthentication)
    {
        uri = null!;
        requiresAuthentication = false;
        if (string.IsNullOrWhiteSpace(src) || src.Length > 4096
            || !Uri.TryCreate(src.Trim(), UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        uri = parsed;
        requiresAuthentication = IsGraphUri(parsed);
        return true;
    }

    /// <summary>True for https://graph.microsoft.com/... (default port). Used to decide whether a bearer token may be attached.</summary>
    public static bool IsGraphUri(Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && string.Equals(uri.Host, GraphHost, StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrEmpty(uri.UserInfo);

    public static IEnumerable<UrlMatch> FindUrls(string text)
    {
        if (text.Length == 0 || (!text.Contains("http", StringComparison.OrdinalIgnoreCase) && !text.Contains("www.", StringComparison.OrdinalIgnoreCase)))
        {
            yield break;
        }

        foreach (Match m in UrlRegex().Matches(text))
        {
            var value = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '\'', '"');
            var candidate = value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + value : value;
            if (TryGetSafeLink(candidate, out var uri))
            {
                yield return new UrlMatch(m.Index, value, uri);
            }
        }
    }

    /// <summary>Restricts filenames for downloads: strips path components and invalid characters, blocks reserved device names.</summary>
    public static string SanitizeFileName(string? name)
    {
        var n = name ?? string.Empty;
        var lastSep = n.LastIndexOfAny(['/', '\\']);
        if (lastSep >= 0)
        {
            n = n[(lastSep + 1)..];
        }

        foreach (var c in Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']))
        {
            n = n.Replace(c, '_');
        }

        n = n.Trim().TrimEnd('.', ' ');
        var stem = Path.GetFileNameWithoutExtension(n).ToUpperInvariant();
        string[] reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
        if (n.Length == 0 || reserved.Contains(stem))
        {
            n = "_" + n;
        }

        return n.Length > 200 ? n[..200] : n;
    }

    [GeneratedRegex(@"\b(?:https?://|www\.)[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();
}
