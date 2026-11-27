using System.Windows;
using System.Windows.Controls;
using TeamsFast.Core.Models;

namespace TeamsFast.App.Views;

/// <summary>Small themed dialog for folder names and confirmations (MessageBox ignores the app theme).</summary>
public partial class PromptWindow : Window
{
    private readonly bool _needsText;

    private PromptWindow(string title, string message, string okText, string? initialText, bool danger)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        OkButton.Content = okText;
        System.Windows.Automation.AutomationProperties.SetName(OkButton, okText);
        if (danger)
        {
            OkButton.Style = (Style)FindResource("DangerButton");
        }

        _needsText = initialText is not null;
        if (_needsText)
        {
            InputBox.Text = initialText;
            System.Windows.Automation.AutomationProperties.SetName(InputBox, message);
            Loaded += (_, _) =>
            {
                InputBox.Focus();
                InputBox.SelectAll();
            };
        }
        else
        {
            InputBox.Visibility = Visibility.Collapsed;
            Loaded += (_, _) => OkButton.Focus();
        }

        UpdateOk();
        SourceInitialized += (_, _) => Services.ThemeService.Current?.ApplyTitleBar(this);
    }

    public string Text => InputBox.Text;

    /// <summary>Asks for a folder name; null when cancelled or empty.</summary>
    public static string? AskName(Window owner, string title, string message, string okText, string initialText = "")
    {
        var dialog = new PromptWindow(title, message, okText, initialText, danger: false) { Owner = owner };
        return dialog.ShowDialog() == true ? ChatFolder.NormalizeName(dialog.Text) : null;
    }

    public static bool Confirm(Window owner, string title, string message, string okText) =>
        new PromptWindow(title, message, okText, null, danger: true) { Owner = owner }.ShowDialog() == true;

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateOk();

    private void UpdateOk() => OkButton.IsEnabled = !_needsText || ChatFolder.NormalizeName(InputBox.Text) is not null;

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
