using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using FinTally.App.Helpers;
using FinTally.App.Services;
using FinTally.App.ViewModels;
using FinTally.Application;
using FinTally.Application.Abstractions;
using FinTally.Application.Models;
using FinTally.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FinTally.App;

public partial class App : System.Windows.Application
{
    private const string MainWindowTitle = "FinTally · 财务核算与供应商对账系统";
    private const int SwRestore = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private SingleInstanceCoordinator? _singleInstance;
    private ServiceProvider? _serviceProvider;
    private WindowsTrayIconService? _trayIconService;
    private IWindowsAutoStartService? _autoStartService;
    private TrayPersistenceOptions _trayOptions = new();
    private MainWindow? _mainWindow;
    private MainWindowViewModel? _mainWindowViewModel;
    private bool _hasShownTrayBalloonThisSession;
    private bool _isExplicitExit;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool startInTray = TrayPersistenceOptions.ShouldStartInTray(e.Args);

        string appRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FinTally");
        string dataDir = Path.Combine(appRoot, "data");
        string backupDir = Path.Combine(appRoot, "backups");
        string logDir = Path.Combine(appRoot, "logs");

        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(backupDir);
        Directory.CreateDirectory(logDir);

        string dbPath = Path.Combine(dataDir, "fintally.db");

        // P1-11 + 托盘持久化唤醒：按当前用户会话与数据库路径隔离单实例锁，二次启动直接唤醒已驻留的主实例窗口
        _singleInstance = SingleInstanceCoordinator.Acquire(dbPath);
        if (!_singleInstance.IsPrimaryInstance)
        {
            if (!startInTray)
            {
                bool signaled = _singleInstance.SignalPrimaryInstanceToActivate();
                if (!signaled && !TryActivateExistingInstance())
                {
                    MessageBox.Show(
                        "FinTally 财务核算与对账系统已在任务栏后台运行中，请单击任务栏右下角托盘图标恢复窗口。",
                        "FinTally 提示",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }

            Shutdown(0);
            return;
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(logDir, "fintally-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        SessionEnding += OnSessionEnding;

        try
        {
            var dbOptions = new DatabaseOptions
            {
                DatabasePath = dbPath,
                BackupDirectory = backupDir,
                MaxBackupRetentionCount = 30
            };

            _trayOptions = new TrayPersistenceOptions();

            var services = new ServiceCollection();
            services.AddFinTallyApplication();
            services.AddFinTallyInfrastructure(dbOptions);
            services.AddSingleton(_trayOptions);
            services.AddSingleton<IWindowsAutoStartService, WindowsAutoStartService>();

            services.AddSingleton<DashboardViewModel>();
            services.AddSingleton<PurchaseManagementViewModel>();
            services.AddSingleton<MaterialManagementViewModel>();
            services.AddSingleton<AccountingCenterViewModel>();
            services.AddSingleton<ReconciliationWorkbenchViewModel>();
            services.AddSingleton<SettingsBackupViewModel>();
            services.AddSingleton<MainWindowViewModel>();
            services.AddSingleton<MainWindow>();

            _serviceProvider = services.BuildServiceProvider();
            _autoStartService = _serviceProvider.GetRequiredService<IWindowsAutoStartService>();

            IDatabaseInitializer initializer = _serviceProvider.GetRequiredService<IDatabaseInitializer>();
            await initializer.InitializeAsync();

            // 从数据库配置加载热备份留存份数与任务栏托盘持久化运行策略
            ISettingsRepository settingsRepo = _serviceProvider.GetRequiredService<ISettingsRepository>();
            IReadOnlyDictionary<string, string> allSettings = await settingsRepo.GetAllAsync();
            if (allSettings.TryGetValue(AppSettingKeys.MaxBackupRetention, out string? retentionStr)
                && int.TryParse(retentionStr, out int savedRetention)
                && savedRetention >= 1)
            {
                dbOptions.MaxBackupRetentionCount = savedRetention;
            }

            _trayOptions.LoadFromSettings(allSettings);

            Log.Information(
                "FinTally 数据库初始化完成：{DbPath}（关闭驻留托盘={MinimizeOnClose}，最小化隐藏托盘={MinimizeOnMinimize}，静默启动={StartInTray}）",
                dbOptions.DatabasePath,
                _trayOptions.MinimizeToTrayOnClose,
                _trayOptions.MinimizeToTrayOnMinimize,
                startInTray);

            InitializeTrayIcon();

            _singleInstance.StartListeningForActivation(() =>
                Dispatcher.BeginInvoke(ShowAndActivateMainWindow));

            _mainWindowViewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            _mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
            _mainWindow.ConfigureTrayLifecycle(
                shouldHideOnClose: () => !_isExplicitExit
                    && _trayOptions.MinimizeToTrayOnClose
                    && (_trayIconService?.IsRegistered ?? false),
                shouldHideOnMinimize: () => !_isExplicitExit
                    && _trayOptions.MinimizeToTrayOnMinimize
                    && (_trayIconService?.IsRegistered ?? false),
                onHideToTrayRequested: () => HideMainWindowToTray(showFirstTimeBalloon: true),
                onExitAfterCloseRequested: () =>
                {
                    if (!_isExplicitExit)
                    {
                        RequestApplicationExit(fromSystemShutdown: false, skipBusyPrompt: true);
                    }
                });

            MainWindow = _mainWindow;

            if (startInTray && (_trayIconService?.IsRegistered ?? false))
            {
                _mainWindow.ShowInTaskbar = false;
                Log.Information("FinTally 已静默启动并驻留任务栏托盘运行。");
            }
            else
            {
                _mainWindow.Show();
            }

            await _mainWindowViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "FinTally 启动失败。");
            _trayIconService?.Dispose();
            _trayIconService = null;
            MessageBox.Show(
                $"应用启动失败：{ex.Message}\n\n详细日志位于：{logDir}",
                "FinTally 启动异常",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            _isExplicitExit = true;
            Shutdown(-1);
        }
    }

    private void InitializeTrayIcon()
    {
        _trayIconService = new WindowsTrayIconService(
            Dispatcher,
            MainWindowTitle,
            GetTrayMenuState);

        _trayIconService.OpenMainWindowRequested += ShowAndActivateMainWindow;
        _trayIconService.HideToTrayRequested += () => HideMainWindowToTray(showFirstTimeBalloon: false);
        _trayIconService.NavigateModuleRequested += OnTrayNavigateModuleRequested;
        _trayIconService.ToggleAutoStartRequested += OnTrayToggleAutoStartRequested;
        _trayIconService.ExitApplicationRequested += () => RequestApplicationExit(fromSystemShutdown: false);
        _trayIconService.SessionEndingExitRequested += () => RequestApplicationExit(fromSystemShutdown: true);

        _trayIconService.Initialize();
    }

    private TrayMenuState GetTrayMenuState()
    {
        bool isVisible = _mainWindow is not null && _mainWindow.IsVisible;
        bool isSupported = _autoStartService?.IsSupported ?? false;
        bool isAutoStartEnabled = isSupported && (_autoStartService?.IsEnabled() ?? false);
        return new TrayMenuState(isVisible, isAutoStartEnabled, isSupported);
    }

    private void ShowAndActivateMainWindow()
    {
        if (_isExiting || _mainWindow is null)
        {
            return;
        }

        _mainWindow.ShowAndRestore();
    }

    private void HideMainWindowToTray(bool showFirstTimeBalloon)
    {
        if (_isExiting || _mainWindow is null)
        {
            return;
        }

        _mainWindow.HideToTray();
        Log.Information("主窗口已隐藏至任务栏系统托盘继续后台运行。");

        if (showFirstTimeBalloon && !_hasShownTrayBalloonThisSession)
        {
            _hasShownTrayBalloonThisSession = true;
            _trayIconService?.ShowBalloon(
                "FinTally 已在后台持续运行",
                "程序已最小化至任务栏托盘。单击托盘图标可随时恢复主窗口，右键托盘图标可完全退出。");
        }
    }

    private void OnTrayNavigateModuleRequested(string moduleKey)
    {
        ShowAndActivateMainWindow();
        _mainWindowViewModel?.NavigateToModule(moduleKey);
    }

    private void OnTrayToggleAutoStartRequested()
    {
        if (_autoStartService is null || !_autoStartService.IsSupported)
        {
            return;
        }

        try
        {
            bool targetState = !_autoStartService.IsEnabled();
            _autoStartService.SetEnabled(targetState);
            WeakReferenceMessenger.Default.Send(new TraySettingsChangedMessage());

            if (_serviceProvider is not null)
            {
                IAuditLogRepository auditRepo = _serviceProvider.GetRequiredService<IAuditLogRepository>();
                TaskSafeRunner.FireAndForget(
                    auditRepo.AppendAsync(
                        "SETTINGS_UPDATE",
                        "windows_autostart",
                        targetState ? "通过托盘菜单开启开机自动启动并静默驻留托盘" : "通过托盘菜单关闭开机自动启动"),
                    "记录开机自启动配置日志");
            }

            _trayIconService?.ShowBalloon(
                "开机自动启动设置已更新",
                targetState
                    ? "已开启开机自动启动，下次登录 Windows 时将静默驻留任务栏托盘运行。"
                    : "已关闭开机自动启动。");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "通过系统托盘切换开机自启动失败。");
            MessageBox.Show(
                $"修改开机自动启动设置失败：{ex.Message}",
                "FinTally 提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void RequestApplicationExit(bool fromSystemShutdown, bool skipBusyPrompt = false)
    {
        if (_isExiting)
        {
            return;
        }

        if (!fromSystemShutdown && !skipBusyPrompt && (_mainWindowViewModel?.IsAnyOperationBusy ?? false))
        {
            ShowAndActivateMainWindow();
            MessageBoxResult confirm = MessageBox.Show(
                "当前仍有财务数据导入、核算、备份或对账任务正在执行。\n\n强行退出可能中断未完成的操作，确定要立即退出 FinTally 吗？",
                "确认退出 FinTally",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }
        }

        _isExplicitExit = true;
        _isExiting = true;

        _trayIconService?.Dispose();
        _trayIconService = null;

        try
        {
            if (_mainWindow is not null && _mainWindow.IsLoaded)
            {
                _mainWindow.Close();
            }
        }
        catch
        {
            // 忽略退出关闭主窗口时的已关闭状态异常
        }

        Shutdown(0);
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        Log.Information("接收到 Windows 会话结束信号（Reason={Reason}），正在释放托盘图标并安全退出。", e.ReasonSessionEnding);
        _isExplicitExit = true;
        _isExiting = true;
        _trayIconService?.Dispose();
        _trayIconService = null;
    }

    private static bool TryActivateExistingInstance()
    {
        try
        {
            IntPtr hWnd = FindWindow(null, MainWindowTitle);
            if (hWnd != IntPtr.Zero)
            {
                ShowWindow(hWnd, SwRestore);
                SetForegroundWindow(hWnd);
                return true;
            }
        }
        catch
        {
            // 忽略窗口句柄查找失败
        }

        return false;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _trayIconService?.Dispose();
            _trayIconService = null;

            _serviceProvider?.Dispose();
            _serviceProvider = null;

            Log.Information("FinTally 正常退出。");
            Log.CloseAndFlush();
        }
        finally
        {
            _singleInstance?.Dispose();
            _singleInstance = null;
        }

        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "UI 线程未处理异常");
        MessageBox.Show(
            $"操作发生未预期错误：{e.Exception.Message}",
            "FinTally 错误",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            Log.Fatal(ex, "应用程序域未处理异常");
        }
    }
}
