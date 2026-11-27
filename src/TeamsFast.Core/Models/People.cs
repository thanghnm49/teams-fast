namespace TeamsFast.Core.Models;

/// <summary>Rules for the "People in your organization" section of the sidebar filter (directory search via GET /users?$search).</summary>
public static class PeopleSearch
{
    /// <summary>Shortest trimmed filter that triggers a directory search.</summary>
    public const int MinQueryLength = 2;

    /// <summary>How many directory users are requested per query.</summary>
    public const int RequestSize = 15;

    /// <summary>Most people shown below the matching chats.</summary>
    public const int MaxShown = 8;

    public static bool ShouldSearch(string? filter) => (filter?.Trim().Length ?? 0) >= MinQueryLength;

    /// <summary>
    /// Removes the signed-in user, people whose 1:1 chat is already listed above, users without an id, and duplicates.
    /// Keeps the directory's order and returns at most <paramref name="max"/> people.
    /// </summary>
    public static IReadOnlyList<UserProfile> Filter(IEnumerable<UserProfile> users, string? myUserId, IEnumerable<string?> listedPeerIds, int max = MaxShown)
    {
        var excluded = new HashSet<string>(listedPeerIds.OfType<string>(), StringComparer.OrdinalIgnoreCase);
        if (myUserId is not null)
        {
            excluded.Add(myUserId);
        }

        var result = new List<UserProfile>();
        foreach (var u in users)
        {
            if (result.Count >= max)
            {
                break;
            }

            if (!string.IsNullOrWhiteSpace(u.Id) && excluded.Add(u.Id))
            {
                result.Add(u);
            }
        }

        return result;
    }

    /// <summary>"Job title · mail" (or the UPN when there is no mail), skipping empty parts.</summary>
    public static string Secondary(UserProfile user) =>
        string.Join(" · ", new[] { user.JobTitle, user.Mail ?? user.UserPrincipalName }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
