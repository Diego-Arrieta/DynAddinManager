using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace DynAddinManager.UI;

/// <summary>
/// Floating CadAddinManager-style window for DynAddinManager.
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

    private async void OnForceFullReloadClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedTarget is not null)
        {
            await _viewModel.ReloadTargetAsync(_viewModel.SelectedTarget, forceRunGraph: false, overrideForceFull: true);
        }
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

    private async void OnClearClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.ClearTempCacheAndCheckGcAsync();
    }

    private void OnOpenLocationClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenSelectedLocation();
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenHelp();
    }

    private void OnTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TargetTreeNode node)
        {
            _viewModel.SelectedTarget = node.Owner;
        }
    }

    private async void OnTreeItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is TreeViewItem item && item.IsSelected && item.DataContext is TargetTreeNode node)
        {
            _viewModel.SelectedTarget = node.Owner;
            await _viewModel.ReloadTargetAsync(node.Owner, forceRunGraph: true);
            e.Handled = true;
        }
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down)
        {
            var tree = _viewModel.SelectedTabIndex == 1 ? TreeNodeModel : TreeZeroTouch;
            tree.Focus();
            if (tree.Items.Count > 0 && tree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem first)
            {
                first.IsSelected = true;
                first.Focus();
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _viewModel.SelectedTarget is not null)
        {
            _ = _viewModel.ReloadTargetAsync(_viewModel.SelectedTarget, forceRunGraph: true);
            e.Handled = true;
        }
    }

    private async void OnTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.SelectedTarget is not null)
        {
            await _viewModel.ReloadTargetAsync(_viewModel.SelectedTarget, forceRunGraph: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && sender is TreeView tree && tree.Items.Count > 0)
        {
            if (tree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem first && first.IsSelected)
            {
                TbxSearch.Focus();
                TbxSearch.SelectAll();
                e.Handled = true;
            }
        }
    }

    private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.F1)
        {
            _viewModel.OpenHelp();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 && _viewModel.SelectedTarget is not null)
        {
            var forceRun = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            await _viewModel.ReloadTargetAsync(_viewModel.SelectedTarget, forceRun);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete &&
                 !TbxSearch.IsKeyboardFocusWithin &&
                 _viewModel.SelectedTarget is not null)
        {
            await _viewModel.RemoveTargetAsync(_viewModel.SelectedTarget);
            e.Handled = true;
        }
    }
}
