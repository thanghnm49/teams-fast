using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;

namespace TeamsFast.Sync;

/// <summary>
/// Looks up display names for user ids that no chat, channel or message told us about (the people who reacted to a message:
/// Graph sends them without a name). One request per id, remembered for the session, including misses; User.ReadBasic.All
/// (already requested for avatars and people search). A 403/404 or a failed request leaves the id as "Unknown user".
/// </summary>
public sealed class UserNameResolver
{
    private const int MaxLookupsPerCall = 20;

    private readonly GraphClient _graph;
    private readonly ILogger? _logger;
    private readonly HashSet<string> _attempted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public UserNameResolver(GraphClient graph, ILogger? logger = null)
    {
        _graph = graph;
        _logger = logger;
    }

    /// <summary>Fetches the names of ids not looked up before and adds them to <paramref name="directory"/>. Returns true when it learned a name.</summary>
    public async Task<bool> ResolveAsync(IEnumerable<string> userIds, PeopleDirectory directory, CancellationToken ct)
    {
        List<string> todo;
        lock (_gate)
        {
            todo = [.. userIds
                .Where(id => !string.IsNullOrWhiteSpace(id) && !directory.TryGetName(id, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(id => _attempted.Add(id))
                .Take(MaxLookupsPerCall)];
        }

        var learned = false;
        foreach (var id in todo)
        {
            try
            {
                if (await _graph.GetUserDisplayNameAsync(id, ct).ConfigureAwait(false) is { } name)
                {
                    learned |= directory.Add(id, name);
                }
            }
            catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or TaskCanceledException or AuthenticationRequiredException)
            {
                _logger?.LogDebug("User name lookup failed: {Kind}", ex.GetType().Name);
            }
        }

        return learned;
    }
}
