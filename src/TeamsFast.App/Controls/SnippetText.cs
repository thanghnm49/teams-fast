using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using TeamsFast.Core.Html;

namespace TeamsFast.App.Controls;

/// <summary>
/// Attached property that fills a <see cref="TextBlock"/> with search snippet runs. Matched terms (Bold runs from
/// <see cref="SearchSnippet"/>) get the mention highlight colours; everything is plain text — no markup is interpreted.
/// </summary>
public static class SnippetText
{
    public static readonly DependencyProperty RunsProperty = DependencyProperty.RegisterAttached(
        "Runs", typeof(IReadOnlyList<TextInline>), typeof(SnippetText), new PropertyMetadata(null, OnRunsChanged));

    public static IReadOnlyList<TextInline>? GetRuns(DependencyObject d) => (IReadOnlyList<TextInline>?)d.GetValue(RunsProperty);

    public static void SetRuns(DependencyObject d, IReadOnlyList<TextInline>? value) => d.SetValue(RunsProperty, value);

    private static void OnRunsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block)
        {
            return;
        }

        block.Inlines.Clear();
        if (e.NewValue is not IReadOnlyList<TextInline> runs)
        {
            return;
        }

        foreach (var r in runs)
        {
            var run = new Run(r.Text);
            if ((r.Style & TextStyle.Bold) != 0)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.BackgroundProperty, "MentionBackground");
                run.SetResourceReference(TextElement.ForegroundProperty, "MentionForeground");
            }

            block.Inlines.Add(run);
        }
    }
}
