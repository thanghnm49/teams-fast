using System.Text.RegularExpressions;

namespace TeamsFast.Core.Configuration;

/// <summary>Validated application configuration. No secrets: this is a public client.</summary>
public sealed record AppConfig
{
    public required string ClientId { get; init; }
    public required string TenantId { get; init; }
    public string RedirectUri { get; init; } = "http://localhost";
    public IReadOnlyList<string> Scopes { get; init; } = DefaultScopes;
    public bool UseBroker { get; init; }
    public bool OfflineCache { get; init; } = true;

    public static readonly IReadOnlyList<string> DefaultScopes =
        ["User.Read", "User.ReadBasic.All", "Chat.ReadWrite", "Presence.Read.All", "Presence.ReadWrite", CalendarScope, ChatFilesScope];

    /// <summary>Calendar agenda (read-only).</summary>
    public const string CalendarScope = "Calendars.Read";

    /// <summary>Uploading chat attachments to the user's OneDrive and sharing them with chat members.</summary>
    public const string ChatFilesScope = "Files.ReadWrite";

    /// <summary>
    /// Optional: uploading files into a channel's SharePoint folder. Needs admin consent; without it the channel attach button is hidden
    /// (never a warning).
    /// </summary>
    public const string ChannelFilesScope = "Files.ReadWrite.All";

    /// <summary>Optional file scopes; informational only, the matching features are hidden when absent.</summary>
    public static readonly IReadOnlyList<string> FilesOptionalScopes = [ChannelFilesScope];

    public bool HasCalendarAccess => HasScope(CalendarScope);

    public bool HasChatFileAccess => HasScope(ChatFilesScope) || HasScope(ChannelFilesScope);

    /// <summary>
    /// Optional, narrower alternative for folder sync only: access to the app's own OneDrive folder and nothing else.
    /// Not in the defaults (Files.ReadWrite already covers the app folder).
    /// </summary>
    public const string AppFolderScope = "Files.ReadWrite.AppFolder";

    /// <summary>"Sync folders through OneDrive" writes folders.json into /me/drive/special/approot.</summary>
    public bool HasFolderSyncAccess => HasScope(ChatFilesScope) || HasScope(ChannelFilesScope) || HasScope(AppFolderScope);

    /// <summary>Channel uploads need Files.ReadWrite.All plus permission to post in channels.</summary>
    public bool HasChannelFileAccess => HasScope(ChannelFilesScope) && HasTeamsAccess && HasScope("ChannelMessage.Send");

    /// <summary>Delegated scopes required to list teams, channels and read channel messages.</summary>
    public static readonly IReadOnlyList<string> TeamsReadScopes =
        ["Team.ReadBasic.All", "Channel.ReadBasic.All", "ChannelMessage.Read.All"];

    /// <summary>Optional channel scopes: posting/replying/reacting, editing/deleting own messages, member list for @mentions.</summary>
    public static readonly IReadOnlyList<string> TeamsOptionalScopes =
        ["ChannelMessage.Send", "ChannelMessage.ReadWrite", "ChannelMember.Read.All"];

    /// <summary>Teams &amp; channels are enabled only when the configured scopes include <see cref="TeamsReadScopes"/>; the app never adds scopes itself.</summary>
    public bool HasTeamsAccess => MissingTeamsScopes.Count == 0;

    public IReadOnlyList<string> MissingTeamsScopes =>
        TeamsReadScopes.Where(s => !HasScope(s)).ToList();

    /// <summary>Optional channel scopes not configured. Informational only: the matching features are simply hidden or degraded.</summary>
    public IReadOnlyList<string> MissingOptionalTeamsScopes =>
        TeamsOptionalScopes.Where(s => !HasScope(s)).ToList();

    public bool HasScope(string scope) => Scopes.Contains(scope, StringComparer.OrdinalIgnoreCase);
}

public sealed class ConfigurationException(string message) : Exception(message)
{
    public ConfigurationException()
        : this("Invalid configuration.")
    {
    }

    public ConfigurationException(string message, Exception inner)
        : this(message + " " + inner.Message)
    {
    }
}

/// <summary>
/// Loads configuration from <c>.env</c> files and environment variables.
/// Keys: AZURE_CLIENT_ID, AZURE_TENANT_ID, AZURE_REDIRECT_URI, GRAPH_SCOPES, TEAMSFAST_USE_BROKER, TEAMSFAST_OFFLINE_CACHE.
/// </summary>
public static partial class AppConfigLoader
{
    private static readonly string[] ForbiddenTenants = ["common", "organizations", "consumers"];

    /// <param name="envFiles">Files in increasing precedence; missing files are skipped.</param>
    /// <param name="environment">Environment variables (highest precedence).</param>
    /// <param name="embeddedContent">Optional build-time embedded .env content: the lowest-precedence source.</param>
    public static AppConfig Load(IEnumerable<string> envFiles, IReadOnlyDictionary<string, string?> environment, string? embeddedContent = null)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(embeddedContent))
        {
            foreach (var (k, v) in DotEnv.Parse(embeddedContent))
            {
                values[k] = v;
            }
        }

        foreach (var file in envFiles)
        {
            if (File.Exists(file))
            {
                foreach (var (k, v) in DotEnv.Parse(File.ReadAllText(file)))
                {
                    values[k] = v;
                }
            }
        }

        foreach (var (k, v) in environment)
        {
            if (v is not null && (k.StartsWith("AZURE_", StringComparison.OrdinalIgnoreCase)
                || k.StartsWith("GRAPH_", StringComparison.OrdinalIgnoreCase)
                || k.StartsWith("TEAMSFAST_", StringComparison.OrdinalIgnoreCase)))
            {
                values[k] = v;
            }
        }

        return FromValues(values);
    }

    public static AppConfig FromValues(IReadOnlyDictionary<string, string> values)
    {
        string Get(string key) => values.TryGetValue(key, out var v) ? v.Trim() : string.Empty;

        var clientId = Get("AZURE_CLIENT_ID");
        if (!Guid.TryParse(clientId, out var clientGuid) || clientGuid == Guid.Empty)
        {
            throw new ConfigurationException("AZURE_CLIENT_ID must be the application (client) ID GUID of your Entra ID app registration.");
        }

        var tenantId = Get("AZURE_TENANT_ID");
        var tenantIsGuid = Guid.TryParse(tenantId, out var tenantGuid);
        if (string.IsNullOrEmpty(tenantId)
            || (tenantIsGuid && tenantGuid == Guid.Empty)
            || ForbiddenTenants.Contains(tenantId, StringComparer.OrdinalIgnoreCase)
            || (!tenantIsGuid && !DomainRegex().IsMatch(tenantId)))
        {
            throw new ConfigurationException("AZURE_TENANT_ID must be your directory (tenant) ID GUID or verified domain. Multi-tenant authorities are not allowed.");
        }

        var redirect = Get("AZURE_REDIRECT_URI");
        if (string.IsNullOrEmpty(redirect))
        {
            redirect = "http://localhost";
        }

        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var redirectUri)
            || !(redirectUri.Scheme == Uri.UriSchemeHttp && redirectUri.IsLoopback))
        {
            throw new ConfigurationException("AZURE_REDIRECT_URI must be a loopback http URI such as http://localhost.");
        }

        var scopesRaw = Get("GRAPH_SCOPES");
        IReadOnlyList<string> scopes = string.IsNullOrEmpty(scopesRaw)
            ? AppConfig.DefaultScopes
            : scopesRaw.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !IsReservedScope(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        if (scopes.Count == 0)
        {
            throw new ConfigurationException("GRAPH_SCOPES must contain at least one delegated Microsoft Graph scope.");
        }

        foreach (var s in scopes)
        {
            if (s.EndsWith("/.default", StringComparison.OrdinalIgnoreCase) || !ScopeRegex().IsMatch(s))
            {
                throw new ConfigurationException($"GRAPH_SCOPES contains an invalid delegated scope: '{s}'.");
            }
        }

        return new AppConfig
        {
            ClientId = clientGuid.ToString(),
            TenantId = tenantId,
            RedirectUri = redirectUri.GetLeftPart(UriPartial.Path).TrimEnd('/'),
            Scopes = scopes,
            UseBroker = ParseBool(Get("TEAMSFAST_USE_BROKER"), false),
            OfflineCache = ParseBool(Get("TEAMSFAST_OFFLINE_CACHE"), true),
        };
    }

    private static bool IsReservedScope(string s) =>
        s.Equals("openid", StringComparison.OrdinalIgnoreCase)
        || s.Equals("profile", StringComparison.OrdinalIgnoreCase)
        || s.Equals("offline_access", StringComparison.OrdinalIgnoreCase);

    private static bool ParseBool(string value, bool fallback) =>
        value.ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => fallback,
        };

    [GeneratedRegex(@"^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$")]
    private static partial Regex DomainRegex();

    [GeneratedRegex(@"^(https://graph\.microsoft\.com/)?[A-Za-z][A-Za-z0-9]*(\.[A-Za-z0-9]+)*$")]
    private static partial Regex ScopeRegex();
}

/// <summary>Minimal .env parser: KEY=VALUE lines, '#' comments, optional single/double quotes.</summary>
public static class DotEnv
{
    public static IEnumerable<KeyValuePair<string, string>> Parse(string content)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line[7..].TrimStart();
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
            {
                value = value[1..^1];
            }
            else
            {
                var hash = value.IndexOf(" #", StringComparison.Ordinal);
                if (hash >= 0)
                {
                    value = value[..hash].TrimEnd();
                }
            }

            yield return new KeyValuePair<string, string>(key, value);
        }
    }
}
