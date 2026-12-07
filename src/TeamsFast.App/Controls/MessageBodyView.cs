using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using TeamsFast.App.Services;
using TeamsFast.Core.Files;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Core.Ui;

namespace TeamsFast.App.Controls;

/// <summary>
/// Renders a sanitized <see cref="MessageDocument"/> with native WPF elements (TextBlock inlines, Borders, Grids).
/// No HTML engine, no scripts: only whitelisted constructs from <see cref="MessageSanitizer"/> exist at this point.
/// </summary>
public sealed class MessageBodyView : StackPanel
{
    public const int MaxInlineImageWidth = 400;
    public const int MaxInlineImageHeight = 480;

    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(
        nameof(Document), typeof(MessageDocument), typeof(MessageBodyView),
        new PropertyMetadata(null, (d, _) => ((MessageBodyView)d).MarkDirty()));

    public static readonly DependencyProperty AttachmentsProperty = DependencyProperty.Register(
        nameof(Attachments), typeof(IReadOnlyList<MessageAttachment>), typeof(MessageBodyView),
        new PropertyMetadata(null, (d, _) => ((MessageBodyView)d).MarkDirty()));

    private static ContextMenu? _codeMenu;
    private static ContextMenu? _fileMenu;
    private bool _dirty;

    /// <summary>Raised (bubbling) when the user clicks a file card or an inline image; the window shows the in-app preview.</summary>
    public static readonly RoutedEvent PreviewRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(PreviewRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(MessageBodyView));

    public event RoutedEventHandler PreviewRequested
    {
        add => AddHandler(PreviewRequestedEvent, value);
        remove => RemoveHandler(PreviewRequestedEvent, value);
    }

    public MessageDocument? Document
    {
        get => (MessageDocument?)GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    public IReadOnlyList<MessageAttachment>? Attachments
    {
        get => (IReadOnlyList<MessageAttachment>?)GetValue(AttachmentsProperty);
        set => SetValue(AttachmentsProperty, value);
    }

    /// <summary>Opens http(s)/mailto links in the default handler after re-validating the URL.</summary>
    public static void OpenExternal(Uri uri)
    {
        if (!UrlPolicy.TryGetSafeLink(uri.OriginalString, out var safe))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(safe.AbsoluteUri) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>
    /// Document and Attachments are usually both set when a row is bound or recycled; the content is built once, at the next measure
    /// (which always comes before the row is drawn, so stale content is never shown).
    /// </summary>
    private void MarkDirty()
    {
        _dirty = true;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (_dirty)
        {
            Rebuild();
        }

        return base.MeasureOverride(constraint);
    }

    private void Rebuild()
    {
        _dirty = false;
        Children.Clear();
        var doc = Document;
        var attachments = Attachments ?? [];
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        if (doc is not null)
        {
            foreach (var block in doc.Blocks)
            {
                if (block is AttachmentRefBlock ar)
                {
                    referenced.Add(ar.AttachmentId);
                }

                var el = BuildBlock(block, attachments);
                if (el is not null)
                {
                    Children.Add(el);
                }
            }
        }

        foreach (var a in attachments)
        {
            if (a.Id is null || !referenced.Contains(a.Id))
            {
                var el = BuildAttachment(a);
                if (el is not null)
                {
                    Children.Add(el);
                }
            }
        }
    }

    private FrameworkElement? BuildBlock(MessageBlock block, IReadOnlyList<MessageAttachment> attachments)
    {
        switch (block)
        {
            case ParagraphBlock p:
                return BuildTextBlock(p.Inlines);
            case HeadingBlock h:
                {
                    var tb = BuildTextBlock(h.Inlines);
                    tb.FontWeight = FontWeights.SemiBold;
                    tb.FontSize = Math.Max(12, (double)FindResource("UiFontSize") + (h.Level <= 2 ? 4 : 2));
                    return tb;
                }

            case QuoteBlock q:
                {
                    var inner = new StackPanel();
                    foreach (var b in q.Blocks)
                    {
                        var el = BuildBlock(b, attachments);
                        if (el is not null)
                        {
                            inner.Children.Add(el);
                        }
                    }

                    var border = new Border
                    {
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(10, 2, 4, 2),
                        Margin = new Thickness(0, 2, 0, 2),
                        Child = inner,
                    };
                    border.SetResourceReference(Border.BorderBrushProperty, "QuoteBar");
                    border.SetResourceReference(TextElement.ForegroundProperty, "TextSecondary");
                    return border;
                }

            case CodeBlock c:
                {
                    var tb = new TextBlock { Text = c.Text, TextWrapping = TextWrapping.NoWrap };
                    tb.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                    var scroller = new CodeScrollViewer
                    {
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = tb,
                    };
                    var border = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 3, 0, 3), Child = scroller, Tag = c.Text };
                    border.SetResourceReference(Border.BackgroundProperty, "CodeBackground");
                    border.ContextMenu = CodeMenu();
                    return border;
                }

            case ListBlock l:
                {
                    var grid = new Grid { Margin = new Thickness(4, 1, 0, 1) };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var row = 0;
                    var n = 1;
                    foreach (var item in l.Items)
                    {
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        var marker = new TextBlock { Text = l.Ordered ? $"{n++}." : "•", Margin = new Thickness(0, 0, 8, 0) };
                        Grid.SetRow(marker, row);
                        grid.Children.Add(marker);
                        var content = new StackPanel();
                        foreach (var b in item)
                        {
                            var el = BuildBlock(b, attachments);
                            if (el is not null)
                            {
                                content.Children.Add(el);
                            }
                        }

                        Grid.SetRow(content, row);
                        Grid.SetColumn(content, 1);
                        grid.Children.Add(content);
                        row++;
                    }

                    return grid;
                }

            case TableBlock t:
                {
                    var grid = new Grid { Margin = new Thickness(0, 3, 0, 3), HorizontalAlignment = HorizontalAlignment.Left };
                    var cols = t.Rows.Max(r => r.Count);
                    for (var i = 0; i < cols; i++)
                    {
                        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    }

                    for (var r = 0; r < t.Rows.Count; r++)
                    {
                        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                        for (var c = 0; c < t.Rows[r].Count; c++)
                        {
                            var cell = new Border { BorderThickness = new Thickness(0, 0, 1, 1), Padding = new Thickness(8, 3, 8, 3), Child = BuildTextBlock(t.Rows[r][c]) };
                            cell.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSubtle");
                            Grid.SetRow(cell, r);
                            Grid.SetColumn(cell, c);
                            grid.Children.Add(cell);
                        }
                    }

                    return grid;
                }

            case RuleBlock:
                {
                    var rule = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 6) };
                    rule.SetResourceReference(Border.BackgroundProperty, "BorderBrushSubtle");
                    return rule;
                }

            case AttachmentRefBlock ar:
                {
                    var a = attachments.FirstOrDefault(x => x.Id == ar.AttachmentId);
                    return a is null ? null : BuildAttachment(a);
                }

            default:
                return null;
        }
    }

    private TextBlock BuildTextBlock(IReadOnlyList<MessageInline> inlines)
    {
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
        foreach (var inline in inlines)
        {
            var el = BuildInline(inline);
            if (el is not null)
            {
                tb.Inlines.Add(el);
            }
        }

        return tb;
    }

    private Inline? BuildInline(MessageInline inline)
    {
        switch (inline)
        {
            case TextInline t:
                return Styled(new Run(t.Text), t.Style);
            case LinkInline l:
                {
                    var link = new Hyperlink(Styled(new Run(l.Text), l.Style)) { NavigateUri = l.Target, ToolTip = l.Target.AbsoluteUri };
                    link.SetResourceReference(TextElement.ForegroundProperty, "LinkForeground");
                    link.RequestNavigate += (_, e) =>
                    {
                        OpenExternal(e.Uri);
                        e.Handled = true;
                    };
                    return link;
                }

            case MentionInline m:
                {
                    var run = new Run("@" + m.Text) { FontWeight = FontWeights.SemiBold };
                    run.SetResourceReference(TextElement.ForegroundProperty, "MentionForeground");
                    run.SetResourceReference(TextElement.BackgroundProperty, "MentionBackground");
                    return run;
                }

            case LineBreakInline:
                return new LineBreak();
            case ImageInline img:
                return BuildImage(img);
            default:
                return null;
        }
    }

    private static Inline Styled(Run run, TextStyle style)
    {
        if (style.HasFlag(TextStyle.Bold))
        {
            run.FontWeight = FontWeights.SemiBold;
        }

        if (style.HasFlag(TextStyle.Italic))
        {
            run.FontStyle = FontStyles.Italic;
        }

        if (style.HasFlag(TextStyle.Underline) || style.HasFlag(TextStyle.Strike))
        {
            var deco = new TextDecorationCollection();
            if (style.HasFlag(TextStyle.Underline))
            {
                deco.Add(TextDecorations.Underline);
            }

            if (style.HasFlag(TextStyle.Strike))
            {
                deco.Add(TextDecorations.Strikethrough);
            }

            run.TextDecorations = deco;
        }

        if (style.HasFlag(TextStyle.Code))
        {
            run.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
            run.SetResourceReference(TextElement.BackgroundProperty, "CodeBackground");
        }

        return run;
    }

    private static Inline BuildImage(ImageInline img)
    {
        (int Width, int Height)? remembered = null;
        if (ImageCache.Current is { } known && known.TryGetRememberedSize(img.Source, out var size))
        {
            remembered = size;
        }

        var (width, height) = InlineImageSizing.Placeholder(img.Width, img.Height, remembered, MaxInlineImageWidth, MaxInlineImageHeight);
        var placeholder = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 3, 0, 3),
            ToolTip = img.Alt,
        };
        placeholder.SetResourceReference(Border.BackgroundProperty, "InsetBackground");

        var cache = ImageCache.Current;
        if (cache is not null && (img.RequiresAuthentication || cache.AllowExternalImages))
        {
            placeholder.Loaded += async (_, _) =>
            {
                if (placeholder.Child is not null)
                {
                    return;
                }

                var bmp = await cache.GetImageAsync(img.Source, img.RequiresAuthentication, MaxInlineImageWidth * 2);
                if (bmp is not null)
                {
                    var image = new Image { Source = bmp, Stretch = Stretch.Uniform, MaxWidth = MaxInlineImageWidth, MaxHeight = MaxInlineImageHeight };
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                    placeholder.Width = double.NaN;
                    placeholder.Height = double.NaN;
                    placeholder.Background = Brushes.Transparent;
                    placeholder.Child = image;
                    placeholder.Cursor = System.Windows.Input.Cursors.Hand;
                    placeholder.ToolTip = string.IsNullOrWhiteSpace(img.Alt) ? "Click to enlarge" : img.Alt + " (click to enlarge)";
                    var target = new PreviewTarget(string.IsNullOrWhiteSpace(img.Alt) ? "Image" : img.Alt!, null, img.Source, img.RequiresAuthentication);
                    placeholder.MouseLeftButtonUp += (_, e) =>
                    {
                        placeholder.RaiseEvent(new PreviewRequestedEventArgs(target));
                        e.Handled = true;
                    };
                }
                else
                {
                    placeholder.Child = new TextBlock { Text = string.IsNullOrWhiteSpace(img.Alt) ? "Image unavailable" : img.Alt, Margin = new Thickness(8), Opacity = 0.7 };
                }
            };
        }
        else
        {
            var link = new Hyperlink(new Run("Open external image: " + img.Source.Host)) { NavigateUri = img.Source };
            link.RequestNavigate += (_, e) => OpenExternal(e.Uri);
            return link;
        }

        return new InlineUIContainer(placeholder) { BaselineAlignment = BaselineAlignment.Bottom };
    }

    private static FrameworkElement? BuildAttachment(MessageAttachment a)
    {
        switch (a.ContentType)
        {
            case "messageReference":
                {
                    // Quoted reply produced by Teams clients; content is JSON with messagePreview / messageSender.
                    string? sender = null;
                    string? preview = null;
                    try
                    {
                        if (!string.IsNullOrEmpty(a.Content))
                        {
                            using var json = JsonDocument.Parse(a.Content);
                            var root = json.RootElement;
                            if (root.TryGetProperty("messagePreview", out var p))
                            {
                                preview = p.GetString();
                            }

                            if (root.TryGetProperty("messageSender", out var s)
                                && s.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object
                                && u.TryGetProperty("displayName", out var dn))
                            {
                                sender = dn.GetString();
                            }
                        }
                    }
                    catch (JsonException)
                    {
                    }

                    var panel = new StackPanel();
                    if (!string.IsNullOrEmpty(sender))
                    {
                        panel.Children.Add(new TextBlock { Text = sender, FontWeight = FontWeights.SemiBold });
                    }

                    panel.Children.Add(new TextBlock { Text = preview ?? "Quoted message", TextWrapping = TextWrapping.Wrap, MaxHeight = 60, TextTrimming = TextTrimming.CharacterEllipsis });
                    var border = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 3, 6, 3), Margin = new Thickness(0, 2, 0, 4), Child = panel, CornerRadius = new CornerRadius(2) };
                    border.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                    border.SetResourceReference(Border.BackgroundProperty, "InsetBackground");
                    border.SetResourceReference(TextElement.ForegroundProperty, "TextSecondary");
                    return border;
                }

            case "reference":
            default:
                {
                    if (a.ContentType is not null && a.ContentType.StartsWith("application/vnd.microsoft.card", StringComparison.OrdinalIgnoreCase))
                    {
                        return Chip("", "Card content", "Interactive cards are not rendered. Open in Teams to view.", null);
                    }

                    if (a.ContentType is "meetingReference" or "forwardedMessageReference")
                    {
                        return Chip("", a.Name ?? "Referenced content", a.ContentType, null);
                    }

                    var name = string.IsNullOrWhiteSpace(a.Name) ? "Attachment" : a.Name!;
                    Uri? target = null;
                    if (a.ContentUrl is not null && UrlPolicy.TryGetSafeLink(a.ContentUrl, out var safe))
                    {
                        target = safe;
                    }

                    return target is null ? Chip("\uE8A5", name, a.ContentType ?? string.Empty, null) : FileChip(name, target);
                }
        }
    }

    /// <summary>The "Copy" menu shared by every code block (the block's text is the placement target's Tag).</summary>
    private static ContextMenu CodeMenu()
    {
        if (_codeMenu is { } existing)
        {
            return existing;
        }

        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "Copy" };
        copy.Click += (_, _) =>
        {
            if (menu.PlacementTarget is FrameworkElement { Tag: string text })
            {
                CopyToClipboard(text);
            }
        };
        menu.Items.Add(copy);
        return _codeMenu = menu;
    }

    /// <summary>The menu shared by every file chip (the target link is the placement target's Tag).</summary>
    private static ContextMenu FileMenu()
    {
        if (_fileMenu is { } existing)
        {
            return existing;
        }

        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open in browser" };
        open.Click += (_, _) =>
        {
            if (menu.PlacementTarget is FrameworkElement { Tag: Uri link })
            {
                OpenExternal(link);
            }
        };
        var copy = new MenuItem { Header = "Copy link" };
        copy.Click += (_, _) =>
        {
            if (menu.PlacementTarget is FrameworkElement { Tag: Uri link })
            {
                CopyToClipboard(link.AbsoluteUri);
            }
        };
        menu.Items.Add(open);
        menu.Items.Add(copy);
        return _fileMenu = menu;
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
        }
    }

    /// <summary>A horizontal-only scroller for code: the vertical wheel is left to the message list instead of being swallowed here.</summary>
    private sealed class CodeScrollViewer : ScrollViewer
    {
        protected override void OnMouseWheel(System.Windows.Input.MouseWheelEventArgs e)
        {
            if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Shift)
            {
                base.OnMouseWheel(e);
            }
        }
    }

    private sealed record ChipParts(Border Root, Grid Layout, TextBlock Icon, TextBlock Subtitle);

    private static ChipParts BuildChip(string icon, string title, string subtitle)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var iconText = new TextBlock { Text = icon, FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        iconText.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        iconText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        grid.Children.Add(iconText);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var sub = new TextBlock { Text = subtitle, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.75 };
        text.Children.Add(sub);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 12, 6),
            Margin = new Thickness(0, 4, 0, 2),
            MaxWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Left,
            BorderThickness = new Thickness(1),
            Child = grid,
        };
        border.SetResourceReference(Border.BackgroundProperty, "InsetBackground");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSubtle");
        return new ChipParts(border, grid, iconText, sub);
    }

    private static Border Chip(string icon, string title, string subtitle, Uri? target)
    {
        var border = BuildChip(icon, title, subtitle).Root;
        if (target is not null)
        {
            border.Cursor = System.Windows.Input.Cursors.Hand;
            border.ToolTip = target.AbsoluteUri;
            border.MouseLeftButtonUp += (_, _) => OpenExternal(target);
        }

        return border;
    }

    private static string FileGlyph(FilePreviewKind kind) => kind == FilePreviewKind.Image ? "\uEB9F" : "\uE8A5";

    /// <summary>A file card: click previews in the app, Ctrl+click or the context menu opens the browser. Resolves size and thumbnail once when first shown.</summary>
    private static Border FileChip(string name, Uri target)
    {
        var parts = BuildChip(FileGlyph(FilePreviewPolicy.Classify(name, null)), name, target.Host);
        var border = parts.Root;
        border.Cursor = System.Windows.Input.Cursors.Hand;
        border.ToolTip = target.AbsoluteUri + "\nClick to preview, Ctrl+click to open in the browser";
        border.MouseLeftButtonUp += (_, e) =>
        {
            if (System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
            {
                OpenExternal(target);
            }
            else
            {
                border.RaiseEvent(new PreviewRequestedEventArgs(new PreviewTarget(name, target)));
            }

            e.Handled = true;
        };

        border.Tag = target;
        border.ContextMenu = FileMenu(); // one shared menu, built the first time any chip needs it

        var requested = false;
        border.Loaded += async (_, _) =>
        {
            if (requested || FilePreviewService.Current is not { } service)
            {
                return;
            }

            requested = true;
            var card = await service.GetCardAsync(target);
            if (card is null)
            {
                return;
            }

            var kind = FilePreviewPolicy.Classify(card.Item.Name, card.Item.MimeType);
            var ext = Path.GetExtension(card.Item.Name).TrimStart('.').ToUpperInvariant();
            parts.Subtitle.Text = string.Join(" · ", new[] { ext, FilePreviewPolicy.FormatSize(card.Item.Size) }.Where(x => x.Length > 0));
            parts.Icon.Text = FileGlyph(kind);
            if (card.Thumbnail is { } thumb)
            {
                var image = new Image { Source = thumb, Stretch = Stretch.UniformToFill, Width = 44, Height = 44 };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                var frame = new Border { Width = 44, Height = 44, CornerRadius = new CornerRadius(6), ClipToBounds = true, Margin = new Thickness(0, 0, 10, 0), Child = image };
                parts.Layout.Children.Remove(parts.Icon);
                parts.Layout.Children.Insert(0, frame);
            }
        };

        return border;
    }
}

/// <summary>Raised by <see cref="MessageBodyView"/> with what the user wants to see in the preview.</summary>
public sealed class PreviewRequestedEventArgs : RoutedEventArgs
{
    public PreviewRequestedEventArgs(PreviewTarget target)
        : base(MessageBodyView.PreviewRequestedEvent)
    {
        Target = target;
    }

    public PreviewTarget Target { get; }
}
