using System.ComponentModel;
using System.Windows;
using FinTally.App.Helpers;
using FinTally.App.ViewModels;
using Wpf.Ui.Controls;

namespace FinTally.App;

public partial class MainWindow : FluentWindow
{
    private WindowState _lastNonMinimizedWindowState = WindowState.Normal;
    private Func<bool>? _shouldHideOnClose;
    private Action? _onHideToTrayRequested;
    private Action? _onExitAfterCloseRequested;

    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();
        WindowBoundsHelper.ApplyWorkAreaSafeBounds(this);
        DataContext = viewModel;
    }

    public void ConfigureTrayLifecycle(
        Func<bool> shouldHideOnClose,
        Action onHideToTrayRequested,
        Action onExitAfterCloseRequested)
    {
        _shouldHideOnClose = shouldHideOnClose;
        _onHideToTrayRequested = onHideToTrayRequested;
        _onExitAfterCloseRequested = onExitAfterCloseRequested;
    }

    public void ShowAndRestore()
    {
        ShowInTaskbar = true;

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = _lastNonMinimizedWindowState;
        }

        Activate();

        // 短暂切换 Topmost 以绕过 Windows 前台窗口锁，确保从托盘或二次启动可靠置顶
        bool previousTopmost = Topmost;
        Topmost = true;
        Topmost = previousTopmost;
        Focus();
    }

    public void HideToTray()
    {
        ShowInTaskbar = false;
        Hide();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        if (WindowState == WindowState.Minimized)
        {
            // 最小化时始终保留任务栏图标，避免用户必须从任务栏托盘重新打开窗口
            if (IsVisible && !ShowInTaskbar)
            {
                ShowInTaskbar = true;
            }

            return;
        }

        _lastNonMinimizedWindowState = WindowState;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_shouldHideOnClose?.Invoke() == true)
        {
            e.Cancel = true;
            _onHideToTrayRequested?.Invoke();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _onExitAfterCloseRequested?.Invoke();
    }
}
