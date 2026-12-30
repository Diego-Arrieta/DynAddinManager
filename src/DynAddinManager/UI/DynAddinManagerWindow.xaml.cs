using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace DynAddinManager.UI;

/// <summary>
/// Floating CadAddinManager-style window hosting the DynAddinManager controls.
/// </summary>
public partial class DynAddinManagerWindow : Window
{
    private readonly DynAddinManagerViewModel _viewModel;

    /// <summary>Creates the window bound to <paramref name="viewModel"/>.</summary>
    public DynAddinManagerWindow(DynAddinManagerViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;
    }

    private async void OnAddDllClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Dynamo DLL (ZeroTouch / NodeModel / ViewExtension)",
            Filter = ".NET Assemblies (*.dll)|*.dll",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.AddSingleDllAsync(dialog.FileName);
        }
    }

    private async void OnAddPackageClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Dynamo Package Folder (containing pkg.json and bin\\)"
        };

        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.AddPackageFolderAsync(dialog.FolderName);
        }
    }

    private async void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedTarget is not null)
        {
            await _viewModel.ReloadTargetAsync(_viewModel.SelectedTarget, forceRunGraph: false);
        }
    }

    private async void OnReloadAndRunClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedTarget is not null)
        {
            await _viewModel.ReloadTargetAsync(_viewModel.SelectedTarget, forceRunGraph: true);
        }
    }

    private async void OnReloadAllClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.ReloadAllLoadedAsync();
    }

    private async void OnUnloadClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedTarget is not null)
        {
            await _viewModel.UnloadTargetAsync(_viewModel.SelectedTarget);
        }
    }

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedTarget is not null)
        {
            await _viewModel.RemoveTargetAsync(_viewModel.SelectedTarget);
        }
    }

    private async void OnCheckGcClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.CheckGcAsync();
    }

    private void OnCopyLogClick(object sender, RoutedEventArgs e)
    {
        var text = _viewModel.ExportLogsText();
        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
        }
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ClearLogs();
    }

    private async void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && _viewModel.SelectedTarget is not null)
        {
            var forceRun = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            await _viewModel.ReloadTargetAsync(_viewModel.SelectedTarget, forceRun);
            e.Handled = true;
        }
    }
}
