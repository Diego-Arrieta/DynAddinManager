using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Persistence;
using DynAddinManager.DynamoIntegration;
using DynAddinManager.UI;
using Dynamo.ViewModels;
using Dynamo.Wpf.Extensions;

namespace DynAddinManager.Extension;

/// <summary>
/// Dynamo <see cref="IViewExtension"/> entry point that installs the Harmony FFI loader patch,
/// adds the <c>Extensions -&gt; DynAddinManager</c> menu item, registers global shortcuts
/// (<c>Ctrl+Shift+M</c> to toggle the manager, <c>Ctrl+Shift+R</c> to reload active targets),
/// and hosts the CadAddinManager-style floating window.
/// </summary>
public sealed class DynAddinManagerViewExtension : IViewExtension
{
    private ViewStartupParams? _startupParams;
    private ViewLoadedParams? _loadedParams;
    private HotReloadOrchestrator? _orchestrator;
    private DynAddinManagerViewModel? _viewModel;
    private DynAddinManagerWindow? _window;
    private MenuItem? _menuItem;
    private ShadowCopyManager? _shadowCopyManager;

    /// <inheritdoc />
    public string UniqueId => "7E6A3F12-9B4C-4D8E-A153-6C2F8D90B4A1";

    /// <inheritdoc />
    public string Name => "DynAddinManager";

    /// <inheritdoc />
    public void Startup(ViewStartupParams viewStartupParams)
    {
        _startupParams = viewStartupParams;
        _shadowCopyManager = new ShadowCopyManager();
        _shadowCopyManager.CleanupStaleDirectories();
        FfiLoaderPatch.Install();
    }

    /// <inheritdoc />
    public void Loaded(ViewLoadedParams viewLoadedParams)
    {
        _loadedParams = viewLoadedParams;
        if (_startupParams is null || _shadowCopyManager is null)
        {
            return;
        }

        if (viewLoadedParams.DynamoWindow is null ||
            viewLoadedParams.DynamoWindow.DataContext is not DynamoViewModel dynamoViewModel)
        {
            return;
        }

        var configStore = new ConfigStore();
        _orchestrator = new HotReloadOrchestrator(dynamoViewModel, _startupParams, viewLoadedParams, _shadowCopyManager);
        _viewModel = new DynAddinManagerViewModel(_orchestrator, configStore, viewLoadedParams.DynamoWindow.Dispatcher);

        _menuItem = new MenuItem { Header = "DynAddinManager" };
        _menuItem.Click += (_, _) => ShowOrActivateWindow();
        viewLoadedParams.AddExtensionMenuItem(_menuItem);

        viewLoadedParams.DynamoWindow.PreviewKeyDown += OnDynamoWindowKeyDown;

        // Automatically load any persisted targets marked LoadOnStartup.
        _ = _viewModel.LoadStartupTargetsAsync();
    }

    private void OnDynamoWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift))
        {
            return;
        }

        if (e.Key == Key.M)
        {
            ShowOrActivateWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.R && _viewModel is not null)
        {
            _ = _viewModel.ReloadAllLoadedAsync();
            e.Handled = true;
        }
    }

    private void ShowOrActivateWindow()
    {
        if (_viewModel is null || _loadedParams is null)
        {
            return;
        }

        if (_window is null || !_window.IsLoaded)
        {
            _window = new DynAddinManagerWindow(_viewModel)
            {
                Owner = _loadedParams.DynamoWindow
            };
            _window.Closed += (_, _) => _window = null;
            _window.Show();
        }
        else
        {
            if (_window.WindowState == WindowState.Minimized)
            {
                _window.WindowState = WindowState.Normal;
            }

            _window.Activate();
        }
    }

    /// <inheritdoc />
    public void Shutdown()
    {
        if (_loadedParams?.DynamoWindow is not null)
        {
            _loadedParams.DynamoWindow.PreviewKeyDown -= OnDynamoWindowKeyDown;
        }

        _window?.Close();
        _window = null;
        _viewModel = null;
        _orchestrator?.Dispose();
        _orchestrator = null;
        FfiLoaderPatch.Uninstall();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Shutdown();
    }
}
