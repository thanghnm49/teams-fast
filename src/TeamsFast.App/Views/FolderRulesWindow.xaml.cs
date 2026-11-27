using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.Core.Models;

namespace TeamsFast.App.Views;

/// <summary>A labelled choice for the rule editor's combo boxes.</summary>
public sealed record RuleChoice<T>(T Value, string Label)
{
    /// <summary>The combo box selection box shows ToString (DisplayMemberPath only applies to the drop-down).</summary>
    public override string ToString() => Label;
}

/// <summary>One editable row of <see cref="FolderRulesWindow"/>.</summary>
public sealed partial class FolderRuleRow : ObservableObject
{
    public FolderRuleRow(IReadOnlyList<RuleChoice<ChatKind?>> kinds, IReadOnlyList<RuleChoice<string?>> people, FolderRule? rule)
    {
        Kinds = kinds;
        People = people;
        Kind = kinds.FirstOrDefault(k => k.Value == rule?.Kind) ?? kinds[0];
        Title = rule?.TitleContains ?? string.Empty;
        Person = people.FirstOrDefault(p => string.Equals(p.Value, rule?.MemberId, StringComparison.OrdinalIgnoreCase)) ?? people[0];
    }

    public IReadOnlyList<RuleChoice<ChatKind?>> Kinds { get; }

    public IReadOnlyList<RuleChoice<string?>> People { get; }

    [ObservableProperty]
    public partial RuleChoice<ChatKind?> Kind { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial RuleChoice<string?> Person { get; set; }

    public FolderRule? ToRule() => new FolderRule
    {
        Kind = Kind.Value,
        TitleContains = Title,
        MemberId = Person.Value,
        MemberName = Person.Value is null ? null : Person.Label,
    }.Normalize();
}

/// <summary>Themed editor for a folder's auto-assign rules (header context menu → Rules…).</summary>
public partial class FolderRulesWindow : Window
{
    private static readonly IReadOnlyList<RuleChoice<ChatKind?>> Kinds =
    [
        new(null, "Any chat"),
        new(ChatKind.Meeting, "Meeting chats"),
        new(ChatKind.Group, "Group chats"),
        new(ChatKind.OneOnOne, "1:1 chats"),
    ];

    private readonly IReadOnlyList<RuleChoice<string?>> _people;
    private readonly ObservableCollection<FolderRuleRow> _rows = [];

    private FolderRulesWindow(string folderTitle, FolderRuleSet? rules, IReadOnlyList<ChatMember> people)
    {
        InitializeComponent();
        Title = "Rules for “" + folderTitle + "”";
        var choices = new List<RuleChoice<string?>> { new(null, "Anyone") };
        choices.AddRange(people.Where(p => p.UserId is not null).Select(p => new RuleChoice<string?>(p.UserId, p.DisplayName)));

        // A rule may name someone no longer in any loaded chat: keep them selectable.
        foreach (var r in rules?.Items ?? [])
        {
            if (r.MemberId is { } id && !choices.Exists(c => string.Equals(c.Value, id, StringComparison.OrdinalIgnoreCase)))
            {
                choices.Add(new RuleChoice<string?>(id, r.MemberName ?? id));
            }
        }

        _people = choices;
        foreach (var r in rules?.Items ?? [])
        {
            _rows.Add(new FolderRuleRow(Kinds, _people, r));
        }

        if (_rows.Count == 0)
        {
            _rows.Add(new FolderRuleRow(Kinds, _people, null));
        }

        RuleList.ItemsSource = _rows;
        _rows.CollectionChanged += (_, _) => UpdateState();
        UpdateState();
        SourceInitialized += (_, _) => Services.ThemeService.Current?.ApplyTitleBar(this);
    }

    public FolderRuleSet? Result { get; private set; }

    /// <summary>Shows the editor; returns true when saved, with the new rules (null for none) in <paramref name="result"/>.</summary>
    public static bool Edit(Window owner, string folderTitle, FolderRuleSet? rules, IReadOnlyList<ChatMember> people, out FolderRuleSet? result)
    {
        var dialog = new FolderRulesWindow(folderTitle, rules, people) { Owner = owner };
        var ok = dialog.ShowDialog() == true;
        result = dialog.Result;
        return ok;
    }

    private void UpdateState()
    {
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddButton.IsEnabled = _rows.Count < FolderRuleSet.MaxRules;
    }

    private void Add_Click(object sender, RoutedEventArgs e) => _rows.Add(new FolderRuleRow(Kinds, _people, null));

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FolderRuleRow row })
        {
            _rows.Remove(row);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Result = FolderRuleSet.Create(_rows.Select(r => r.ToRule()).OfType<FolderRule>());
        DialogResult = true;
    }
}
