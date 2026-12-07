using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using TeamsFast.App.Controls;
using TeamsFast.App.Services;
using TeamsFast.App.ViewModels;
using TeamsFast.Core.Models;

namespace TeamsFast.App.Views;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _shell;
    private readonly SettingsStore _settings;
    private MessageStreamViewModel? _conversation;
    private MessageStreamViewModel? _thread;
    private TextBox? _mentionBox;
    private readonly PinnedListScroller _messageScroller;
    private readonly PinnedListScroller _threadScroller;
    private int _mentionStart = -1;

    public MainWindow(ShellViewModel shell, SettingsStore settings)
    {
        InitializeComponent();
        _shell = shell;
        _settings = settings;
        DataContext = shell;
        _messageScroller = new PinnedListScroller(MessageList);
        _messageScroller.PinnedChanged += pinned =>
        {
            if (_conversation is { } open && open.IsPinnedToBottom != pinned)
            {
                open.IsPinnedToBottom = pinned;
            }
        };
        _messageScroller.Scrolled += MessageList_Scrolled;
        _threadScroller = new PinnedListScroller(ThreadList);
        _threadScroller.PinnedChanged += pinned =>
        {
            if (_thread is { } open && open.IsPinnedToBottom != pinned)
            {
                open.IsPinnedToBottom = pinned;
            }
        };
        _threadScroller.Scrolled += ThreadList_Scrolled;

        var s = settings.Current;
        Width = s.WindowWidth;
        Height = s.WindowHeight;
        if (s.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }

        SidebarColumn.Width = new GridLength(s.SidebarWidth);
        ApplySidebarCollapsed(shell.IsSidebarCollapsed);
        shell.PropertyChanged += Shell_PropertyChanged;
        shell.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.ShowTaskbarBadge))
            {
                UpdateTaskbarBadge();
            }
        };
        shell.ShowWindowRequested += (_, _) => ShowFromTray();
        Activated += (_, _) => _shell.SetForeground(true);
        Deactivated += (_, _) => _shell.SetForeground(false);
        IsVisibleChanged += (_, e) => _shell.SetWindowVisible((bool)e.NewValue);
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _shell.SetForeground(false);
            }
        };
        PreviewKeyDown += Window_PreviewKeyDown;
        AddHandler(MessageBodyView.PreviewRequestedEvent, new RoutedEventHandler(OnPreviewRequested));
    }

    /// <summary>When true the window really closes (Exit from tray); otherwise close hides to tray.</summary>
    public bool AllowClose { get; set; }

    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveWindowState();
        if (!AllowClose && _settings.Current.CloseToTray && _shell.IsSignedIn)
        {
            e.Cancel = true;
            Hide();
            _shell.SetForeground(false);
            return;
        }

        base.OnClosing(e);
    }

    private void SaveWindowState()
    {
        var s = _settings.Current;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            s.WindowWidth = ActualWidth;
            s.WindowHeight = ActualHeight;
        }

        if (!_shell.IsSidebarCollapsed && SidebarColumn.ActualWidth > 0)
        {
            s.SidebarWidth = SidebarColumn.ActualWidth;
        }

        _settings.Save();
    }

    private void Shell_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShellViewModel.IsSidebarCollapsed):
                ApplySidebarCollapsed(_shell.IsSidebarCollapsed);
                break;
            case nameof(ShellViewModel.Conversation):
                AttachConversation(_shell.Conversation);
                break;
            case nameof(ShellViewModel.UnreadCount):
                UpdateTaskbarBadge();
                break;
        }
    }

    private void UpdateTaskbarBadge()
    {
        var count = _settings.Current.ShowTaskbarBadge ? _shell.UnreadCount : 0;
        TaskbarItemInfo.Overlay = TaskbarBadge.Render(count);
        TaskbarItemInfo.Description = count > 0 ? TaskbarBadge.Description(count) : null;
    }

    private void ApplySidebarCollapsed(bool collapsed)
    {
        if (collapsed)
        {
            if (SidebarColumn.ActualWidth > 0)
            {
                _settings.Current.SidebarWidth = SidebarColumn.ActualWidth;
            }

            SidebarColumn.Width = new GridLength(0);
            SplitterColumn.Width = new GridLength(0);
            Sidebar.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarColumn.Width = new GridLength(Math.Clamp(_settings.Current.SidebarWidth, 200, 520));
            SplitterColumn.Width = new GridLength(4);
            Sidebar.Visibility = Visibility.Visible;
        }
    }

    private void Splitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _settings.Current.SidebarWidth = SidebarColumn.ActualWidth;
        _settings.Save();
    }

    // ---------------- Conversation / message list ----------------

    private void AttachConversation(MessageStreamViewModel? conv)
    {
        if (_conversation is not null)
        {
            _conversation.ScrollToEndRequested -= Conversation_ScrollToEndRequested;
            _conversation.JumpToLatestRequested -= Conversation_JumpToLatestRequested;
            _conversation.FocusComposerRequested -= Conversation_FocusComposerRequested;
            _conversation.PropertyChanged -= Conversation_PropertyChanged;
        }

        _conversation = conv;
        _messageScroller.Reset();
        if (conv is not null)
        {
            conv.IsPinnedToBottom = true;
        }

        MentionPopup.IsOpen = false;
        AttachThread(conv?.Thread);
        if (conv is not null)
        {
            conv.ScrollToEndRequested += Conversation_ScrollToEndRequested;
            conv.JumpToLatestRequested += Conversation_JumpToLatestRequested;
            conv.FocusComposerRequested += Conversation_FocusComposerRequested;
            conv.PropertyChanged += Conversation_PropertyChanged;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Composer.Focus());
        }
    }

    private void Conversation_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MessageStreamViewModel.Thread))
        {
            AttachThread(_conversation?.Thread);
        }
    }

    private void AttachThread(MessageStreamViewModel? thread)
    {
        if (_thread is not null)
        {
            _thread.ScrollToEndRequested -= Thread_ScrollToEndRequested;
            _thread.FocusComposerRequested -= Thread_FocusComposerRequested;
        }

        _thread = thread;
        _threadScroller.Reset();
        MentionPopup.IsOpen = false;
        if (thread is not null)
        {
            thread.IsPinnedToBottom = true;
            thread.ScrollToEndRequested += Thread_ScrollToEndRequested;
            thread.FocusComposerRequested += Thread_FocusComposerRequested;
        }
        else if (_conversation is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Composer.Focus());
        }
    }

    private void Thread_ScrollToEndRequested(object? sender, ScrollToEndEventArgs e) => _threadScroller.RequestEnd(e.FromMe);

    private void Thread_FocusComposerRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            ThreadComposer.Focus();
            ThreadComposer.CaretIndex = ThreadComposer.Text.Length;
        });

    private void Conversation_FocusComposerRequested(object? sender, EventArgs e)
    {
        Composer.Focus();
        Composer.CaretIndex = Composer.Text.Length;
    }

    private void Conversation_JumpToLatestRequested(object? sender, EventArgs e) => _messageScroller.JumpToLatest();

    private void Conversation_ScrollToEndRequested(object? sender, ScrollToEndEventArgs e) => _messageScroller.RequestEnd(e.FromMe);

    private void MessageList_Scrolled(ScrollViewer sv, ScrollChangedEventArgs e)
    {
        if (_conversation is { } open && _messageScroller.IsPinned && open.Messages.Count > MessageStreamViewModel.MaxLiveMessages)
        {
            // Back at the bottom after reading history: release the old rows (not inside the scroll callback).
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _conversation?.TrimIfPinned());
        }

        if (e.VerticalChange < 0 && !_messageScroller.IsAnchoring)
        {
            TryLoadOlder(sv);
        }
    }

    /// <summary>
    /// Requests the next history page when the list is near the top. Also called from wheel/keyboard input because a list
    /// already at offset 0 raises no ScrollChanged, which would otherwise leave the user unable to reach older messages.
    /// </summary>
    private void TryLoadOlder(ScrollViewer sv) => TryLoadOlder(sv, _messageScroller, _conversation);

    private static void TryLoadOlder(ScrollViewer sv, PinnedListScroller scroller, MessageStreamViewModel? stream)
    {
        if (sv.VerticalOffset < 60 && !scroller.IsAnchoring && stream is { IsLoadingOlder: false, HasMoreHistory: true } open)
        {
            _ = scroller.RunAnchoredAsync(() => open.LoadOlderCommand.ExecuteAsync(null));
        }
    }

    /// <summary>A thread opens with its newest replies; older ones load a page at a time near the top, like the chat list.</summary>
    private void ThreadList_Scrolled(ScrollViewer sv, ScrollChangedEventArgs e)
    {
        if (_thread is { } open && _threadScroller.IsPinned && open.Messages.Count > MessageStreamViewModel.MaxLiveMessages)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _thread?.TrimIfPinned());
        }

        if (e.VerticalChange < 0 && !_threadScroller.IsAnchoring)
        {
            TryLoadOlder(sv, _threadScroller, _thread);
        }
    }

    private void ThreadList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0 && _threadScroller.ScrollViewer is { } sv)
        {
            TryLoadOlder(sv, _threadScroller, _thread);
        }
    }

    private void ThreadList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.Up or Key.Home && _threadScroller.ScrollViewer is { } sv)
        {
            TryLoadOlder(sv, _threadScroller, _thread);
        }
    }

    private void MessageList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0 && _messageScroller.ScrollViewer is { } sv)
        {
            TryLoadOlder(sv);
        }
    }

    private void MessageList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.End && Keyboard.Modifiers == ModifierKeys.Control && _conversation is { } latest)
        {
            e.Handled = true;
            latest.JumpToLatestCommand.Execute(null);
            return;
        }

        if (e.Key is Key.PageUp or Key.Up or Key.Home && _messageScroller.ScrollViewer is { } sv)
        {
            TryLoadOlder(sv);
        }
    }

    // ---------------- Composer ----------------

    /// <summary>Shared by the conversation composer and the thread composer; the view model is the box's DataContext.</summary>
    /// <summary>Enter or Down in the subject line moves to the message body; the subject alone never sends.</summary>
    private void SubjectBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Down or Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Composer.Focus();
        }
    }

    private void Composer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.DataContext is not MessageStreamViewModel vm)
        {
            return;
        }

        if (MentionPopup.IsOpen)
        {
            switch (e.Key)
            {
                case Key.Down:
                    MentionList.SelectedIndex = Math.Min(MentionList.Items.Count - 1, MentionList.SelectedIndex + 1);
                    e.Handled = true;
                    return;
                case Key.Up:
                    MentionList.SelectedIndex = Math.Max(0, MentionList.SelectedIndex - 1);
                    e.Handled = true;
                    return;
                case Key.Enter or Key.Tab:
                    CommitMention();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    MentionPopup.IsOpen = false;
                    e.Handled = true;
                    return;
            }
        }

        if ((e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control) || (e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            // Images and files on the clipboard become attachments; plain text pastes as usual.
            e.Handled = TryPasteAttachments(vm);
            return;
        }

        switch (e.Key)
        {
            case Key.Enter when (Keyboard.Modifiers & ModifierKeys.Shift) != 0:
                {
                    var caret = box.CaretIndex;
                    box.Text = box.Text.Insert(caret, Environment.NewLine);
                    box.CaretIndex = caret + Environment.NewLine.Length;
                    e.Handled = true;
                    break;
                }

            case Key.Enter when !e.IsRepeat && box.IsKeyboardFocusWithin:
                if (vm.SendCommand.CanExecute(null))
                {
                    vm.SendCommand.Execute(null);
                }

                e.Handled = true;
                break;
            case Key.Escape:
                if (vm.IsThread && !vm.IsEditing && !vm.IsReplying)
                {
                    _conversation?.CloseThreadCommand.Execute(null);
                }
                else
                {
                    vm.CancelComposerModeCommand.Execute(null);
                }

                e.Handled = true;
                break;
            case Key.Up when box.Text.Length == 0:
                e.Handled = vm.EditLastOwnMessage();
                break;
        }
    }

    // ---------------- Composer attachments (paste, drag & drop, picker) ----------------

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".bmp"];

    private MessageStreamViewModel? ComposerTarget(object sender) =>
        (sender as FrameworkElement)?.Tag as string == "thread" ? _thread : _conversation;

    private bool TryPasteAttachments(MessageStreamViewModel vm)
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                AddPaths(vm, Clipboard.GetFileDropList().Cast<string>());
                return true;
            }

            if (Clipboard.ContainsImage() && !Clipboard.ContainsText() && Clipboard.GetImage() is { } bitmap)
            {
                var (image, thumb, error) = ImageAttachmentLoader.FromBitmap(bitmap);
                vm.ErrorText = image is null ? error : vm.AddImage("Pasted image", image, thumb!);
                return true;
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            vm.ErrorText = "Couldn't read the clipboard.";
            return true;
        }

        return false;
    }

    private void AddPaths(MessageStreamViewModel vm, IEnumerable<string> paths)
    {
        string? error = null;
        foreach (var path in paths.Take(AttachmentPolicyLimits.MaxDropped))
        {
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ImageExtensions.Contains(ext)
                && Core.Html.AttachmentPolicy.TryValidateLocalFile(path, Core.Html.AttachmentPolicy.MaxImageBytes, out var file, out _))
            {
                try
                {
                    var (image, thumb, imageError) = ImageAttachmentLoader.FromBytes(System.IO.File.ReadAllBytes(file!.FullName));
                    if (image is not null)
                    {
                        error = vm.AddImage(file.Name, image, thumb!) ?? error;
                        continue;
                    }

                    if (!vm.CanAttachFiles)
                    {
                        error = imageError;
                        continue;
                    }
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    error = "Couldn't read " + System.IO.Path.GetFileName(path) + ".";
                    continue;
                }
            }

            error = vm.AddFile(path) is { } fileError ? System.IO.Path.GetFileName(path) + ": " + fileError : error;
        }

        vm.ErrorText = error;
    }

    private void Composer_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && ComposerTarget(sender) is not null)
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Composer_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && ComposerTarget(sender) is { } vm)
        {
            AddPaths(vm, paths);
            e.Handled = true;
        }
    }

    private void AttachFile_Click(object sender, RoutedEventArgs e)
    {
        if (ComposerTarget(sender) is not { CanAttachFiles: true } vm)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Attach files",
            Multiselect = true,
            CheckFileExists = true,
            DereferenceLinks = false,
        };
        if (dialog.ShowDialog(this) == true)
        {
            AddPaths(vm, dialog.FileNames);
        }
    }

    private static class AttachmentPolicyLimits
    {
        public const int MaxDropped = 20;
    }

    // Note: while a TSF IME (e.g. Vietnamese Telex/VNI) is composing, WPF reports Key.ImeProcessed instead of
    // Key.Enter, so committing a composition never triggers "send".

    private void Composer_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox box || box.DataContext is not MessageStreamViewModel vm)
        {
            return;
        }

        var text = box.Text;
        var caret = box.CaretIndex;
        var at = caret > 0 ? text.LastIndexOf('@', caret - 1) : -1;
        if (at >= 0 && (at == 0 || char.IsWhiteSpace(text[at - 1])))
        {
            var query = text[(at + 1)..caret];
            if (!query.Contains('\n', StringComparison.Ordinal) && query.Length <= 40)
            {
                var candidates = vm.MentionCandidates(query);
                if (candidates.Count > 0)
                {
                    _mentionStart = at;
                    _mentionBox = box;
                    MentionPopup.PlacementTarget = box;
                    MentionList.ItemsSource = candidates;
                    MentionList.SelectedIndex = 0;
                    MentionPopup.IsOpen = true;
                    return;
                }
            }
        }

        _mentionStart = -1;
        MentionPopup.IsOpen = false;
    }

    private void MentionList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => CommitMention();

    private void CommitMention()
    {
        if (_mentionBox is not { DataContext: MessageStreamViewModel vm } box || _mentionStart < 0 || MentionList.SelectedItem is not ChatMember member)
        {
            MentionPopup.IsOpen = false;
            return;
        }

        var caret = box.CaretIndex;
        var token = "@" + member.DisplayName + " ";
        var text = box.Text;
        box.Text = text[.._mentionStart] + token + text[caret..];
        box.CaretIndex = _mentionStart + token.Length;
        vm.AddMention(member);
        MentionPopup.IsOpen = false;
        _mentionStart = -1;
        box.Focus();
    }

    // ---------------- Global shortcuts ----------------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.F)
        {
            ShowSearch();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
        {
            _shell.ShowCalendarCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _shell.Preview.IsOpen)
        {
            _shell.Preview.CloseCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _shell.IsSearchOpen)
        {
            _shell.IsSearchOpen = false;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _shell.IsCalendarOpen && !_shell.IsSettingsOpen)
        {
            _shell.IsCalendarOpen = false;
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.K:
                    if (_shell.IsTeamView)
                    {
                        _shell.ShowChatsCommand.Execute(null);
                    }

                    if (_shell.IsSidebarCollapsed)
                    {
                        _shell.IsSidebarCollapsed = false;
                    }

                    FilterBox.Focus();
                    FilterBox.SelectAll();
                    e.Handled = true;
                    return;
                case Key.N:
                    NewChat_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.Escape && _shell.IsSettingsOpen)
        {
            _shell.IsSettingsOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && FilterBox.IsKeyboardFocusWithin && _shell.SidebarItems.Count > 0)
        {
            _shell.OpenFirstSidebarItem();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && FilterBox.IsKeyboardFocusWithin && ChatList.Items.Count > 0)
        {
            // Down from the filter box moves into the list (chats open on selection, people with Enter). Headers are skipped.
            var first = _shell.SidebarItems.FirstOrDefault(i => i is not FolderHeaderViewModel);
            if (first is null)
            {
                return;
            }

            ChatList.SelectedIndex = ChatList.SelectedIndex >= 0 && ChatList.SelectedItem is not FolderHeaderViewModel
                ? ChatList.SelectedIndex
                : _shell.SidebarItems.IndexOf(first);
            ChatList.ScrollIntoView(ChatList.SelectedItem);
            ChatList.UpdateLayout();
            (ChatList.ItemContainerGenerator.ContainerFromIndex(ChatList.SelectedIndex) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
    }

    // ---------------- Sidebar: people from the directory ----------------

    private void MessageMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MessageViewModel m })
        {
            m.IsActionsOpen = true;
        }
    }

    private void ChatList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(ChatList, source) is ListBoxItem { DataContext: PersonResultViewModel person })
        {
            _shell.OpenPersonCommand.Execute(person);
        }
    }

    private void ChatList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ChatList.SelectedItem is PersonResultViewModel person)
        {
            _shell.OpenPersonCommand.Execute(person);
            e.Handled = true;
        }
        else if (e.Key == Key.Left && Keyboard.Modifiers == ModifierKeys.None && ChatList.SelectedItem is ChatListItemViewModel chat)
        {
            // Left collapses the folder of the focused chat; Right expands the collapsed folder just above the focused row.
            _shell.CollapseFolderOf(chat);
            FocusSelectedSidebarRow();
            e.Handled = true;
        }
        else if (e.Key == Key.Right && Keyboard.Modifiers == ModifierKeys.None && ChatList.SelectedItem is SidebarItemViewModel row)
        {
            _shell.ExpandFolderAbove(row);
            e.Handled = true;
        }
    }

    private void FocusSelectedSidebarRow() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (ChatList.SelectedItem is { } item)
        {
            ChatList.ScrollIntoView(item);
            (ChatList.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem)?.Focus();
        }
        else
        {
            ChatList.Focus();
        }
    });

    // ---------------- Sidebar: chat folders ----------------

    private Point? _dragStart;
    private FolderHeaderViewModel? _dropHeader;
    private const string ChatDragFormat = "TeamsFast.ChatId";

    private static FolderHeaderViewModel? HeaderOf(object sender) => (sender as FrameworkElement)?.DataContext switch
    {
        FolderHeaderViewModel h => h,
        FolderTabViewModel { IsAll: false } t => t.ToHeader(),
        _ => null,
    };

    // ---- Folder tab strip ----

    private const string FolderDragFormat = "TeamsFast.FolderId";
    private Point? _tabDragStart;
    private FolderTabViewModel? _tabMarked;

    private static FolderTabViewModel? TabOf(object? source)
    {
        for (var d = source as DependencyObject; d is not null; d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is FrameworkElement { DataContext: FolderTabViewModel tab } fe && fe.Name == "Tab")
            {
                return tab;
            }
        }

        return null;
    }

    private void FolderTab_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _tabDragStart = (sender as FrameworkElement)?.DataContext is FolderTabViewModel { CanReorder: true } ? e.GetPosition(FolderTabStrip) : null;

    private void FolderTab_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_tabDragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
        {
            _tabDragStart = null;
            return;
        }

        var delta = e.GetPosition(FolderTabStrip) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _tabDragStart = null;
        if ((sender as FrameworkElement)?.DataContext is FolderTabViewModel { FolderId: { } id })
        {
            _tabDragging = true;
            DragDrop.DoDragDrop(FolderTabStrip, new DataObject(FolderDragFormat, id), DragDropEffects.Move);
            _tabDragging = false;
            MarkTab(null, false, false);
        }
    }

    private bool _tabDragging;

    private void FolderTab_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _tabDragStart = null;
        if (!_tabDragging && (sender as FrameworkElement)?.DataContext is FolderTabViewModel tab)
        {
            _shell.SelectTabCommand.Execute(tab);
        }
    }

    private void MarkTab(FolderTabViewModel? tab, bool before, bool after, bool dropTarget = false)
    {
        if (!ReferenceEquals(_tabMarked, tab))
        {
            if (_tabMarked is not null)
            {
                _tabMarked.InsertBefore = false;
                _tabMarked.InsertAfter = false;
                _tabMarked.IsDropTarget = false;
            }

            _tabMarked = tab;
        }

        if (tab is not null)
        {
            tab.InsertBefore = before;
            tab.InsertAfter = after;
            tab.IsDropTarget = dropTarget;
        }
    }

    /// <summary>For a dragged folder: the tab under the pointer and whether the insertion point is before or after it.</summary>
    private (FolderTabViewModel? Tab, bool Before) FolderInsertion(DragEventArgs e)
    {
        var tab = TabOf(e.OriginalSource);
        if (tab is null || ItemsControl.ContainerFromElement(FolderTabStrip, (DependencyObject)e.OriginalSource) is not FrameworkElement container)
        {
            return (null, false);
        }

        return (tab, e.GetPosition(container).Y < container.ActualHeight / 2);
    }

    private void FolderTab_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetDataPresent(FolderDragFormat))
        {
            var (tab, before) = FolderInsertion(e);
            e.Effects = tab is null ? DragDropEffects.None : DragDropEffects.Move;
            MarkTab(tab, before, tab is not null && !before);
        }
        else if (e.Data.GetDataPresent(ChatDragFormat))
        {
            var tab = TabOf(e.OriginalSource);
            var ok = tab is { IsAll: false };
            e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
            MarkTab(ok ? tab : null, false, false, ok);
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void FolderTab_DragLeave(object sender, DragEventArgs e) => MarkTab(null, false, false);

    private void FolderTab_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        MarkTab(null, false, false);
        if (e.Data.GetData(FolderDragFormat) is string folderId)
        {
            var (tab, before) = FolderInsertion(e);
            var user = _shell.FolderTabs.Where(t => t.CanReorder).ToList();
            if (tab is not null)
            {
                // Insertion point as an index among the user folders; All and Favorites clamp to the first position.
                var at = tab.CanReorder ? user.IndexOf(tab) + (before ? 0 : 1) : 0;
                var from = user.FindIndex(t => t.FolderId == folderId);
                _ = _shell.ReorderFolderAsync(folderId, from >= 0 && at > from ? at - 1 : at);
            }
        }
        else if (e.Data.GetData(ChatDragFormat) is string chatId && TabOf(e.OriginalSource) is { IsAll: false, FolderId: { } target }
                 && _shell.SidebarItems.OfType<ChatListItemViewModel>().FirstOrDefault(c => c.Id == chatId) is { } chat)
        {
            _ = _shell.MoveChatToFolderAsync(chat, target);
        }
    }

    private void FolderHeader_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (HeaderOf(sender) is { IsFolder: true } header)
        {
            _shell.ToggleFolderCollapsedCommand.Execute(header);
            e.Handled = true;
        }
    }

    private void FolderToggle_Click(object sender, RoutedEventArgs e) => _shell.ToggleFolderCollapsedCommand.Execute(HeaderOf(sender));

    private void FolderMoveUp_Click(object sender, RoutedEventArgs e) => _shell.MoveFolderUpCommand.Execute(HeaderOf(sender));

    private void FolderMoveDown_Click(object sender, RoutedEventArgs e) => _shell.MoveFolderDownCommand.Execute(HeaderOf(sender));

    private void FolderNew_Click(object sender, RoutedEventArgs e) => _ = NewFolderAsync(null);

    private async void FolderRename_Click(object sender, RoutedEventArgs e)
    {
        if (HeaderOf(sender) is { IsUserFolder: true } header
            && PromptWindow.AskName(this, "Rename folder", "Folder name", "Rename", header.Title) is { } name)
        {
            await _shell.RenameFolderAsync(header, name);
        }
    }

    private async void FolderRules_Click(object sender, RoutedEventArgs e)
    {
        if (HeaderOf(sender) is { IsFolder: true } header
            && FolderRulesWindow.Edit(this, header.Title, _shell.RulesOf(header), _shell.KnownPeople(), out var rules))
        {
            await _shell.SetFolderRulesAsync(header, rules);
        }
    }

    private async void FolderDelete_Click(object sender, RoutedEventArgs e)
    {
        if (HeaderOf(sender) is { IsUserFolder: true } header
            && PromptWindow.Confirm(this, "Delete folder", $"Delete the folder \u201C{header.Title}\u201D? Its chats move back to Recent. No chats are deleted.", "Delete"))
        {
            await _shell.DeleteFolderAsync(header);
        }
    }

    private async Task NewFolderAsync(ChatListItemViewModel? chat)
    {
        if (PromptWindow.AskName(this, "New folder", chat is null ? "Folder name" : "Folder name (the chat moves into it)", "Create") is { } name)
        {
            await _shell.CreateFolderAsync(name, chat);
        }
    }

    /// <summary>Fills "Move to folder" with the account's folders, "New folder…" and "Remove from folder".</summary>
    private void MoveToFolder_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender) || sender is not MenuItem { DataContext: ChatListItemViewModel chat } menu)
        {
            return;
        }

        menu.Items.Clear();
        foreach (var folder in _shell.Folders)
        {
            var name = folder.IsBuiltIn ? ChatFolder.FavoritesName : folder.Name;
            var item = new MenuItem { Header = chat.Model.AutoFolderId == folder.Id ? name + " (by rule)" : name, IsCheckable = false };
            item.IsChecked = chat.Model.FolderId == folder.Id;
            item.IsEnabled = !item.IsChecked;
            var id = folder.Id;
            item.Click += (_, _) => _ = _shell.MoveChatToFolderAsync(chat, id);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var create = new MenuItem { Header = "New folder…" };
        create.Click += (_, _) => _ = NewFolderAsync(chat);
        menu.Items.Add(create);
        var remove = new MenuItem { Header = "Remove from folder", IsEnabled = chat.Model.EffectiveFolderId is not null };
        remove.Click += (_, _) => _ = _shell.MoveChatToFolderAsync(chat, null);
        menu.Items.Add(remove);
    }

    private void ChatList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _dragStart = e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(ChatList, source) is ListBoxItem { DataContext: ChatListItemViewModel { IsHidden: false } }
            ? e.GetPosition(ChatList)
            : null;

    /// <summary>Dragging a chat row starts a move; drop it on a folder header (or a chat in that folder), or on Recent to unfile it.</summary>
    private void ChatList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed)
        {
            _dragStart = null;
            return;
        }

        var delta = e.GetPosition(ChatList) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragStart = null;
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(ChatList, source) is ListBoxItem { DataContext: ChatListItemViewModel chat })
        {
            DragDrop.DoDragDrop(ChatList, new DataObject(ChatDragFormat, chat.Id), DragDropEffects.Move);
            SetDropHeader(null);
        }
    }

    private (FolderHeaderViewModel? Header, string? FolderId, bool Valid) DropTarget(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(ChatDragFormat) || e.OriginalSource is not DependencyObject source)
        {
            return (null, null, false);
        }

        return ItemsControl.ContainerFromElement(ChatList, source) switch
        {
            ListBoxItem { DataContext: FolderHeaderViewModel { AcceptsDrop: true } h } => (h, h.FolderId, true),
            ListBoxItem { DataContext: ChatListItemViewModel { IsHidden: false } c } => (null, c.Model.EffectiveFolderId, true),
            _ => (null, null, false),
        };
    }

    private void SetDropHeader(FolderHeaderViewModel? header)
    {
        if (!ReferenceEquals(_dropHeader, header))
        {
            _dropHeader?.IsDropTarget = false;
            _dropHeader = header;
            _dropHeader?.IsDropTarget = true;
        }
    }

    private void ChatList_DragOver(object sender, DragEventArgs e)
    {
        var (header, _, valid) = DropTarget(e);
        e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
        SetDropHeader(header);
        e.Handled = true;
    }

    private void ChatList_DragLeave(object sender, DragEventArgs e) => SetDropHeader(null);

    private void ChatList_Drop(object sender, DragEventArgs e)
    {
        var (_, folderId, valid) = DropTarget(e);
        SetDropHeader(null);
        if (valid && e.Data.GetData(ChatDragFormat) is string chatId
            && _shell.SidebarItems.OfType<ChatListItemViewModel>().FirstOrDefault(c => c.Id == chatId) is { } chat)
        {
            _ = _shell.MoveChatToFolderAsync(chat, folderId);
        }

        e.Handled = true;
    }

    // ---------------- Message search ----------------

    private void SearchMessages_Click(object sender, RoutedEventArgs e) => ShowSearch();

    public void ShowSearch()
    {
        _shell.OpenSearchCommand.Execute(null);
        if (_shell.IsSearchOpen)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
            });
        }
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_shell.Search is not { } search)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                search.SearchCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Down when SearchResultList.Items.Count > 0:
                SearchResultList.SelectedIndex = 0;
                (SearchResultList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
                e.Handled = true;
                break;
        }
    }

    private void SearchResultList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(SearchResultList, source) is ListBoxItem { DataContext: SearchResultViewModel result })
        {
            _shell.Search?.OpenCommand.Execute(result);
        }
    }

    private void SearchResultList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SearchResultList.SelectedItem is SearchResultViewModel result)
        {
            _shell.Search?.OpenCommand.Execute(result);
            e.Handled = true;
        }
    }

    // ---------------- File / image preview ----------------

    private void OnPreviewRequested(object sender, RoutedEventArgs e)
    {
        if (e is PreviewRequestedEventArgs args)
        {
            _shell.Preview.Open(args.Target);
            e.Handled = true;
        }
    }

    private void PreviewBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _shell.Preview.CloseCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>Clicks on the card itself must not reach the backdrop (which closes the preview).</summary>
    private void PreviewCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void PreviewImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            var preview = _shell.Preview;
            preview.Zoom = 1;
            preview.FitToWindow = !preview.FitToWindow;
            e.Handled = true;
        }
    }

    private void PreviewImage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control)
        {
            return;
        }

        var preview = _shell.Preview;
        preview.FitToWindow = false;
        preview.Zoom = Math.Clamp(preview.Zoom * Math.Pow(1.1, e.Delta / 120.0), 0.1, 8);
        e.Handled = true;
    }

    private void PreviewPage_Loaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PreviewPageViewModel page)
        {
            _ = page.ShowAsync();
        }
    }

    private void PreviewPage_Unloaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PreviewPageViewModel page)
        {
            page.Hide();
        }
    }

    private async void PreviewDownload_Click(object sender, RoutedEventArgs e)
    {
        var preview = _shell.Preview;
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = preview.SuggestedFileName, OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        if (await preview.DownloadToAsync(dialog.FileName) is { } error)
        {
            MessageBox.Show(this, error, "Download", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        var vm = _shell.CreateNewChatViewModel();
        if (vm is null)
        {
            return;
        }

        var dialog = new NewChatWindow(vm) { Owner = this };
        dialog.ShowDialog();
    }

#if DEBUG
    /// <summary>Development captures only: opens a popup or dialog so its styling can be captured.</summary>
    /// <summary>Dev preview: scrolls the Settings page to a named card (for captures).</summary>
    internal void ShowSettingsCard(string name) =>
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => (FindName(name) as FrameworkElement)?.BringIntoView());

    internal void OpenDevPopup(string which)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            switch (which.ToUpperInvariant())
            {
                case "PRESENCE":
                    Presence_Click(this, new RoutedEventArgs());
                    break;
                case "DENSITY":
                    DensityBox.IsDropDownOpen = true;
                    break;
                case "NEWCHAT":
                    NewChat_Click(this, new RoutedEventArgs());
                    break;
                case "NEWFOLDER":
                    _ = NewFolderAsync(null);
                    break;
                case "RULES":
                    if (_shell.SidebarItems.OfType<FolderHeaderViewModel>().FirstOrDefault(h => h.RulesSummary is not null) is { } ruled
                        && ChatList.ItemContainerGenerator.ContainerFromItem(ruled) is ListBoxItem ruledRow
                        && VisualTreeHelperFind<Border>(ruledRow) is { } ruledHeader)
                    {
                        FolderRules_Click(ruledHeader, new RoutedEventArgs());
                    }

                    break;
                case "DELETEFOLDER":
                    if (_shell.SidebarItems.OfType<FolderHeaderViewModel>().FirstOrDefault(h => h.IsUserFolder) is { } doomed
                        && ChatList.ItemContainerGenerator.ContainerFromItem(doomed) is ListBoxItem doomedRow
                        && VisualTreeHelperFind<Border>(doomedRow) is { } doomedHeader)
                    {
                        FolderDelete_Click(doomedHeader, new RoutedEventArgs());
                    }

                    break;
                case "FOLDERMENU":
                    if (_shell.SidebarItems.OfType<FolderHeaderViewModel>().FirstOrDefault(h => h.IsUserFolder) is { } header
                        && ChatList.ItemContainerGenerator.ContainerFromItem(header) is ListBoxItem headerRow
                        && VisualTreeHelperFind<Border>(headerRow) is { ContextMenu: { } headerMenu } headerBorder)
                    {
                        headerMenu.PlacementTarget = headerBorder;
                        headerMenu.Placement = PlacementMode.Bottom;
                        headerMenu.IsOpen = true;
                    }

                    break;
                case "MOVEMENU":
                    if (_shell.SidebarItems.OfType<ChatListItemViewModel>().Skip(2).FirstOrDefault() is { } chat
                        && ChatList.ItemContainerGenerator.ContainerFromItem(chat) is ListBoxItem chatRow
                        && VisualTreeHelperFind<StackPanel>(chatRow) is { ContextMenu: { } chatMenu } chatPanel)
                    {
                        chatMenu.PlacementTarget = chatPanel;
                        chatMenu.Placement = PlacementMode.Bottom;
                        chatMenu.IsOpen = true;
                        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                        {
                            if (chatMenu.Items.OfType<MenuItem>().FirstOrDefault(m => Equals(m.Header, "Move to folder")) is { } move)
                            {
                                move.IsSubmenuOpen = true;
                            }
                        });
                    }

                    break;
                case "TOOLTIP":
                    if (MeButton.ToolTip is string text)
                    {
                        MeButton.ToolTip = new ToolTip { Content = text, PlacementTarget = MeButton, Placement = PlacementMode.Right, IsOpen = true };
                    }

                    break;
            }
        });
    }
#endif

    private void TeamsNotice_Click(object sender, RoutedEventArgs e)
    {
        if (_shell.TeamsNotice is { } notice)
        {
            MessageBox.Show(this, notice, "Teams & channels", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void Presence_Click(object sender, RoutedEventArgs e)
    {
        if (MeButton.ContextMenu is { } menu)
        {
            menu.DataContext = _shell;
            menu.PlacementTarget = MeButton;
            menu.Placement = PlacementMode.Right;
            menu.IsOpen = true;
        }
    }

    private void PresenceChoice_Click(object sender, RoutedEventArgs e)
    {
        // Submenu items live in their own popup, so a command binding through the ContextMenu ancestor is unreliable; handle it here.
        if (e.OriginalSource is MenuItem { DataContext: PresenceChoice choice })
        {
            e.Handled = true;
            MeButton.ContextMenu!.IsOpen = false;
            _shell.SetPresenceCommand.Execute(choice);
        }
    }

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatListItemViewModel item })
        {
            _shell.ToggleFavoriteCommand.Execute(item);
        }
    }

    private void ToggleHidden_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChatListItemViewModel item })
        {
            _shell.ToggleHiddenCommand.Execute(item);
        }
    }

    // The context menu's DataContext is the chat row, so the shell-level toggle is synced by hand.
    private void ShowHiddenChats_Loaded(object sender, RoutedEventArgs e) => ((MenuItem)sender).IsChecked = _shell.ShowHiddenChats;

    private void ShowHiddenChats_Click(object sender, RoutedEventArgs e) => _shell.ShowHiddenChats = ((MenuItem)sender).IsChecked;

    private static T? VisualTreeHelperFind<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T t)
            {
                return t;
            }

            if (VisualTreeHelperFind<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
