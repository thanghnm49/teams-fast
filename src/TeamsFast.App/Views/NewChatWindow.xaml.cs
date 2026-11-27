using System.Windows;
using System.Windows.Input;
using TeamsFast.App.ViewModels;

namespace TeamsFast.App.Views;

public partial class NewChatWindow : Window
{
    private readonly NewChatViewModel _vm;

    public NewChatWindow(NewChatViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.CloseRequested += (_, ok) =>
        {
            DialogResult = ok;
            Close();
        };
        Loaded += (_, _) => QueryBox.Focus();
        SourceInitialized += (_, _) => Services.ThemeService.Current?.ApplyTitleBar(this);
    }

    private void ResultList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultList.SelectedItem is UserResultViewModel u)
        {
            _vm.ToggleCommand.Execute(u);
        }
    }

    private void ResultList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && ResultList.SelectedItem is UserResultViewModel u)
        {
            _vm.ToggleCommand.Execute(u);
            e.Handled = true;
        }
    }
}
