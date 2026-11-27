using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.Core.Models;

namespace TeamsFast.App.ViewModels;

/// <summary>A row of the chat sidebar: a chat, or a person from the directory search.</summary>
public abstract partial class SidebarItemViewModel : ObservableObject
{
    /// <summary>Section label rendered above this item ("People in your organization"), or null. Chat sections are <see cref="FolderHeaderViewModel"/> rows.</summary>
    [ObservableProperty]
    public partial string? SectionHeader { get; set; }
}

/// <summary>A directory user shown under "People in your organization" while filtering. Opening it opens or creates the 1:1 chat.</summary>
public sealed partial class PersonResultViewModel : SidebarItemViewModel
{
    public PersonResultViewModel(UserProfile user)
    {
        User = user;
    }

    public UserProfile User { get; }

    public string UserId => User.Id;

    public string DisplayName => User.DisplayName;

    public string Secondary => PeopleSearch.Secondary(User);

    public string AccessibleText => string.IsNullOrEmpty(Secondary) ? DisplayName : DisplayName + ", " + Secondary;

    [ObservableProperty]
    public partial string? Availability { get; set; }

    /// <summary>True while the 1:1 chat with this person is being opened or created.</summary>
    [ObservableProperty]
    public partial bool IsOpening { get; set; }
}

/// <summary>
/// A section header row of the chat sidebar: a folder (Favorites or a user folder), "Recent" or "Hidden". Headers are list items so
/// the list stays virtualized; their containers are not focusable, so Up/Down skip them and they can't be selected.
/// </summary>
public sealed partial class FolderHeaderViewModel : SidebarItemViewModel
{
    public FolderHeaderViewModel(string key)
    {
        Key = key;
    }

    public string Key { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolder), nameof(IsUserFolder), nameof(AccessibleText))]
    public partial SidebarSectionKind Kind { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUserFolder))]
    public partial string? FolderId { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleText))]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleText))]
    public partial int UnreadCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleText))]
    public partial bool IsCollapsed { get; set; }

    /// <summary>Tooltip of the rules glyph; null when the folder has no rules.</summary>
    [ObservableProperty]
    public partial string? RulesSummary { get; set; }

    [ObservableProperty]
    public partial bool CanMoveUp { get; set; }

    [ObservableProperty]
    public partial bool CanMoveDown { get; set; }

    /// <summary>True while a dragged chat is over this header.</summary>
    [ObservableProperty]
    public partial bool IsDropTarget { get; set; }

    /// <summary>Folders collapse; Recent and Hidden don't.</summary>
    public bool IsFolder => Kind == SidebarSectionKind.Folder;

    /// <summary>A folder the user made: it can be renamed, reordered and deleted (Favorites can't).</summary>
    public bool IsUserFolder => IsFolder && FolderId != ChatFolder.FavoritesId;

    /// <summary>Recent and folders accept dropped chats; Hidden doesn't.</summary>
    public bool AcceptsDrop => Kind != SidebarSectionKind.Hidden;

    /// <summary>What Narrator reads: "Folder Projects, 3 unread, expanded".</summary>
    public string AccessibleText => ChatSidebarLayout.AccessibleName(Kind, Title, UnreadCount, IsCollapsed);

    public void Update(SidebarHeaderEntry entry)
    {
        Kind = entry.Kind;
        FolderId = entry.FolderId;
        Title = entry.Title;
        UnreadCount = entry.UnreadCount;
        IsCollapsed = entry.IsCollapsed;
        CanMoveUp = entry.CanMoveUp;
        CanMoveDown = entry.CanMoveDown;
        RulesSummary = entry.RulesSummary;
        OnPropertyChanged(nameof(AcceptsDrop));
    }
}
