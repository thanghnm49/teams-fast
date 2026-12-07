using System.Collections.ObjectModel;
using System.Collections.Specialized;
using TeamsFast.Core.Ui;

namespace TeamsFast.Tests;

public class InlineImageSizingTests
{
    [Fact]
    public void Markup_size_wins_and_is_capped_to_the_bubble()
    {
        var (w, h) = InlineImageSizing.Placeholder(800, 400, remembered: (100, 100), maxWidth: 400, maxHeight: 480);

        Assert.Equal(400, w);
        Assert.Equal(200, h);
    }

    [Fact]
    public void Remembered_size_replaces_the_default_when_the_markup_has_none()
    {
        var (w, h) = InlineImageSizing.Placeholder(null, null, remembered: (960, 600), maxWidth: 400, maxHeight: 480);

        Assert.Equal(400, w);
        Assert.Equal(250, h);
    }

    [Fact]
    public void Placeholder_matches_the_finished_picture()
    {
        // A tall picture is limited by the maximum height, exactly like Image with Stretch=Uniform and MaxHeight.
        var placeholder = InlineImageSizing.Placeholder(null, null, remembered: (300, 900), maxWidth: 400, maxHeight: 480);
        var finished = InlineImageSizing.Fit(300, 900, 400, 480);

        Assert.Equal(finished, placeholder);
        Assert.Equal(480, placeholder.Height);
        Assert.Equal(160, placeholder.Width);
    }

    [Fact]
    public void Unknown_size_keeps_the_old_default()
    {
        Assert.Equal((400d, 160d), InlineImageSizing.Placeholder(null, null, null, 400, 480));
        Assert.Equal((250d, 160d), InlineImageSizing.Placeholder(250, null, null, 400, 480));
    }

    [Fact]
    public void Degenerate_sizes_never_give_zero()
    {
        Assert.Equal((400d, 160d), InlineImageSizing.Placeholder(null, null, (0, 0), 400, 480));
        var (w, h) = InlineImageSizing.Fit(4000, 1, 400, 480);
        Assert.True(w >= 1 && h >= 1);
    }
}

public class ListSyncTests
{
    private sealed class Row(string name)
    {
        public string Name { get; } = name;
    }

    private static (ObservableCollection<Row> List, List<NotifyCollectionChangedAction> Events) Track(params Row[] rows)
    {
        var list = new ObservableCollection<Row>(rows);
        var events = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => events.Add(e.Action);
        return (list, events);
    }

    [Fact]
    public void Reaches_the_desired_order()
    {
        Row a = new("a"), b = new("b"), c = new("c"), d = new("d"), e = new("e");
        var (list, _) = Track(a, b, c, d);

        ListSync.Apply(list, [d, e, a, c], list.Move);

        Assert.Equal([d, e, a, c], list);
    }

    [Fact]
    public void Removes_unwanted_rows_before_any_move()
    {
        Row a = new("a"), b = new("b"), c = new("c"), d = new("d");
        var (list, events) = Track(a, b, c, d);

        ListSync.Apply(list, [d, a], list.Move);

        Assert.Equal([d, a], list);
        // Two removals first, then a single move of d: nothing is shifted around for rows that are leaving.
        Assert.Equal([NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Move], events);
    }

    [Fact]
    public void An_unchanged_list_raises_nothing()
    {
        Row a = new("a"), b = new("b");
        var (list, events) = Track(a, b);

        ListSync.Apply(list, [a, b], list.Move);

        Assert.Empty(events);
    }

    [Fact]
    public void Empty_desired_clears_the_list()
    {
        Row a = new("a");
        var (list, _) = Track(a);

        ListSync.Apply(list, [], list.Move);

        Assert.Empty(list);
    }
}
