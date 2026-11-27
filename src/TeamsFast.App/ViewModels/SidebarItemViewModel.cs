using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.Core.Models;

namespace TeamsFast.App.ViewModels;

/// <summary>A row of the chat sidebar: a chat, or a person from the directory search.</summary>
public abstract partial class SidebarItemViewModel : ObservableObject
{
    /// <summary>Section label rendered above this item ("Favorites"/"Recent"/"Hidden"/"People…"), or null.</summary>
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
