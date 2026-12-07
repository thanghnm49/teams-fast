namespace TeamsFast.Core.Models;

/// <summary>
/// Maps user ids to display names for one conversation. Graph returns reaction authors without a display name, so names come from
/// the chat or channel members, people seen elsewhere, the senders of loaded messages and, as a last resort, a directory lookup.
/// Ids compare case-insensitively. Safe to use from several threads.
/// </summary>
public sealed class PeopleDirectory
{
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _names.Count;
            }
        }
    }

    /// <summary>Records a name. Blank ids or names are ignored; an existing name is only replaced when <paramref name="overwrite"/> is set.</summary>
    /// <returns>True when the directory changed.</returns>
    public bool Add(string? userId, string? displayName, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(displayName))
        {
            return false;
        }

        var name = displayName.Trim();
        lock (_gate)
        {
            if (_names.TryGetValue(userId, out var current) && (!overwrite || current == name))
            {
                return false;
            }

            _names[userId] = name;
            return true;
        }
    }

    /// <summary>Records every member that has an id and a name. Returns true when something new was learned.</summary>
    public bool AddRange(IEnumerable<ChatMember> members)
    {
        var changed = false;
        foreach (var m in members)
        {
            changed |= Add(m.UserId, m.DisplayName);
        }

        return changed;
    }

    public bool TryGetName(string? userId, out string name)
    {
        name = string.Empty;
        if (string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        lock (_gate)
        {
            return _names.TryGetValue(userId, out name!);
        }
    }
}
