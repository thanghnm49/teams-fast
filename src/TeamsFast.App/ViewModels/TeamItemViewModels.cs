using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.Core.Models;

namespace TeamsFast.App.ViewModels;

/// <summary>A team button in the rail.</summary>
public sealed partial class TeamItemViewModel : ObservableObject
{
    public TeamItemViewModel(TeamInfo team)
    {
        Model = team;
    }

    public TeamInfo Model { get; private set; }

    public string Id => Model.Id;

    public string DisplayName => Model.DisplayName;

    public string ToolTip => Model.IsArchived ? Model.DisplayName + " (archived)" : Model.DisplayName;

    public void Update(TeamInfo team)
    {
        Model = team;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(ToolTip));
    }
}

/// <summary>A channel row in the sidebar while a team is selected.</summary>
public sealed partial class ChannelItemViewModel : ObservableObject
{
    public ChannelItemViewModel(ChannelInfo channel)
    {
        Model = channel;
    }

    public ChannelInfo Model { get; private set; }

    public string Id => Model.Id;

    public string DisplayName => Model.DisplayName;

    /// <summary>Segoe Fluent Icons glyph: # for standard, lock for private, people for shared channels.</summary>
    public string Icon => Model.Membership switch
    {
        ChannelMembership.Private => "",
        ChannelMembership.Shared => "",
        _ => "#",
    };

    public bool IsGlyphIcon => Model.Membership != ChannelMembership.Standard;

    public string ToolTip => Model.Membership switch
    {
        ChannelMembership.Private => "Private channel",
        ChannelMembership.Shared => "Shared channel",
        _ => Model.Description ?? Model.DisplayName,
    };

    /// <summary>Activity newer than the last time this channel was opened here (local estimate; Graph has no channel read state).</summary>
    [ObservableProperty]
    public partial bool HasNewActivity { get; set; }

    public void Update(ChannelInfo channel)
    {
        Model = channel;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(IsGlyphIcon));
        OnPropertyChanged(nameof(ToolTip));
    }
}
