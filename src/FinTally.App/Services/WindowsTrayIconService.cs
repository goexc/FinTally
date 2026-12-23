using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using FinTally.App.Helpers;
using Serilog;

namespace FinTally.App.Services;

public sealed record TrayMenuState(
    bool IsMainWindowVisible,
    bool IsAutoStartEnabled,
    bool IsAutoStartSupported);

/// <summary>
/// 基于原生 Win32 Shell_NotifyIconW 与独立不可见顶层消息窗口的系统托盘持久化服务。
/// 特性：高 DPI 图标加载、Explorer 重启后自动重建托盘图标、原生弹出菜单、Focus Assist 友好气泡提示、会话关闭响应。
/// </summary>
public sealed class WindowsTrayIconService : IDisposable
{
    private const uint TrayIconId = 1;
    private const int WmApp = 0x8000;
    private const int WmTrayIcon = WmApp + 1;
    private const int WmNull = 0x0000;
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;
    private const int WmContextMenu = 0x007B;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = 0x0401;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetVersion = 0x00000004;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NifShowTip = 0x00000080;

    private const uint NotifyIconVersion4 = 4;

    private const uint NiifInfo = 0x00000001;
    private const uint NiifRespectQuietTime = 0x00000080;

    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private static readonly IntPtr IdiApplication = new(32512);

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExToolWindow = 0x00000080;

    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfUnchecked = 0x00000000;
    private const uint MfChecked = 0x00000008;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmNoNotify = 0x0080;

    private const uint CmdOpenMainWindow = 1001;
    private const uint CmdHideToTray = 1002;
    private const uint CmdNavDashboard = 1010;
    private const uint CmdNavPurchase = 1011;
    private const uint CmdNavMaterial = 1012;
    private const uint CmdNavAccounting = 1013;
    private const uint CmdNavReconcile = 1014;
    private const uint CmdNavSettings = 1015;
    private const uint CmdNavSystem = 1016;
    private const uint CmdToggleAutoStart = 1020;
    private const uint CmdExitApplication = 1099;

    private readonly Dispatcher _dispatcher;
    private readonly string _tooltip;
    private readonly Func<TrayMenuState> _menuStateProvider;

    private HwndSource? _messageWindow;
    private IntPtr _hIcon;
    private bool _ownsIconHandle;
    private uint _taskbarCreatedMessage;
    private bool _usingVersion4;
    private bool _isRegistered;
    private bool _isMenuOpen;
    private bool _disposed;

    public bool IsRegistered => _isRegistered && !_disposed;

    public event Action? OpenMainWindowRequested;
    public event Action? HideToTrayRequested;
    public event Action<string>? NavigateModuleRequested;
    public event Action? ToggleAutoStartRequested;
    public event Action? ExitApplicationRequested;
    public event Action? SessionEndingExitRequested;

    public WindowsTrayIconService(
        Dispatcher dispatcher,
        string tooltip,
        Func<TrayMenuState> menuStateProvider)
    {
        _dispatcher = dispatcher;
        _tooltip = Truncate(tooltip, 127);
        _menuStateProvider = menuStateProvider;
    }

    public bool Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_messageWindow is not null)
        {
            return _isRegistered;
        }

        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

        // 创建不可见顶层窗口（非 HWND_MESSAGE），确保能够接收 TaskbarCreated 与 WM_ENDSESSION 广播消息
        var parameters = new HwndSourceParameters("FinTally_TrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = WsPopup,
            ExtendedWindowStyle = WsExToolWindow,
            ParentWindow = IntPtr.Zero
        };

        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);

        (_hIcon, _ownsIconHandle) = LoadTrayIconHandle();
        bool added = AddOrRestoreIcon();

        if (added)
        {
            Log.Information("系统托盘图标已注册并就绪（Version4={Version4}）。", _usingVersion4);
        }
        else
        {
            Log.Warning("系统托盘图标初始注册失败（Win32Error={Error}）。", Marshal.GetLastWin32Error());
        }

        return added;
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed || !_isRegistered || _messageWindow is null)
        {
            return;
        }

        NOTIFYICONDATA data = CreateBaseIconData();
        data.uFlags = NifInfo | NifShowTip;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        data.dwInfoFlags = NiifInfo | NiifRespectQuietTime;

        Shell_NotifyIconW(NimModify, ref data);
    }

    private bool AddOrRestoreIcon()
    {
        if (_disposed || _messageWindow is null)
        {
            return false;
        }

        NOTIFYICONDATA data = CreateBaseIconData();
        data.uFlags = NifMessage | NifIcon | NifTip | NifShowTip;
        data.uCallbackMessage = WmTrayIcon;
        data.hIcon = _hIcon;
        data.szTip = _tooltip;

        bool added = Shell_NotifyIconW(NimAdd, ref data);
        if (!added)
        {
            // 若旧句柄残留导致 Add 返回 false，尝试 Modify 恢复
            added = Shell_NotifyIconW(NimModify, ref data);
        }

        if (added)
        {
            NOTIFYICONDATA verData = CreateBaseIconData();
            verData.uTimeoutOrVersion = NotifyIconVersion4;
            _usingVersion4 = Shell_NotifyIconW(NimSetVersion, ref verData);
            _isRegistered = true;
        }
        else
        {
            _isRegistered = false;
        }

        return added;
    }

    private NOTIFYICONDATA CreateBaseIconData()
    {
        return new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _messageWindow?.Handle ?? IntPtr.Zero,
            uID = TrayIconId,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed)
        {
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && unchecked((uint)msg) == _taskbarCreatedMessage)
        {
            Log.Information("检测到 Windows 任务栏 (Explorer) 重启，正在自动恢复系统托盘图标。");
            AddOrRestoreIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmQueryEndSession)
        {
            // 不阻塞系统关机、注销或安装程序 Restart Manager 关闭应用
            handled = true;
            return new IntPtr(1);
        }

        if (msg == WmEndSession)
        {
            if (wParam != IntPtr.Zero)
            {
                // Restart Manager / 系统注销要求返回前同步完成清理标记，避免 BeginInvoke 竞态被强杀
                SessionEndingExitRequested?.Invoke();
            }
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmTrayIcon)
        {
            int trayEvent = unchecked((int)(lParam.ToInt64() & 0xFFFF));

            if (_usingVersion4)
            {
                switch (trayEvent)
                {
                    case NinSelect:
                    case NinKeySelect:
                    case WmLButtonDblClk:
                        _dispatcher.BeginInvoke(() => OpenMainWindowRequested?.Invoke());
                        handled = true;
                        break;

                    case WmContextMenu:
                        ShowContextMenu(wParam);
                        handled = true;
                        break;
                }
            }
            else
            {
                switch (trayEvent)
                {
                    case WmLButtonUp:
                    case WmLButtonDblClk:
                        _dispatcher.BeginInvoke(() => OpenMainWindowRequested?.Invoke());
                        handled = true;
                        break;

                    case WmRButtonUp:
                    case WmContextMenu:
                        ShowContextMenu(IntPtr.Zero);
                        handled = true;
                        break;
                }
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu(IntPtr anchorWParam)
    {
        if (_disposed || _isMenuOpen || _messageWindow is null)
        {
            return;
        }

        _isMenuOpen = true;
        IntPtr hMenu = IntPtr.Zero;
        try
        {
            TrayMenuState state = _menuStateProvider();
            hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero)
            {
                return;
            }

            AppendMenuW(hMenu, MfString, (UIntPtr)CmdOpenMainWindow, "打开 FinTally 主窗口");
            SetMenuDefaultItem(hMenu, CmdOpenMainWindow, 0);

            uint hideFlags = MfString | (state.IsMainWindowVisible ? 0 : MfGrayed);
            AppendMenuW(hMenu, hideFlags, (UIntPtr)CmdHideToTray, "隐藏至任务栏托盘");

            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            if (AppEditionPolicy.IsModuleEnabled("dashboard"))
            {
                AppendMenuW(hMenu, MfString, (UIntPtr)CmdNavDashboard, "概览看板");
            }
            if (AppEditionPolicy.IsModuleEnabled("purchase"))
            {
                AppendMenuW(hMenu, MfString, (UIntPtr)CmdNavPurchase, "采购开单");
            }
            if (AppEditionPolicy.IsModuleEnabled("material"))
            {
                AppendMenuW(hMenu, MfString, (UIntPtr)CmdNavMaterial, "物料与价格");
            }
            if (AppEditionPolicy.IsModuleEnabled("accounting"))
            {
                AppendMenuW(hMenu, MfString, (UIntPtr)CmdNavAccounting, "财务核算");
            }
            if (AppEditionPolicy.IsModuleEnabled("reconcile"))
            {
                AppendMenuW(hMenu, MfString, (UIntPtr)CmdNavReconcile, "供应商对账");
            }
            if (AppEditionPolicy.IsModuleEnabled("settings"))
            {
                AppendMenuW(hMenu, MfString, (UIntPtr)CmdNavSettings, "设置与备份");
            }
            if (AppEditionPolicy.IsModuleEnabled("system"))
            {
                AppendMenuW(hMenu, MfString, (UIntPtr)CmdNavSystem, "系统管理");
            }

            if (AppEditionPolicy.AllowTrayAutoStartToggle)
            {
                AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
                uint autoStartFlags = MfString
                    | (state.IsAutoStartEnabled ? MfChecked : MfUnchecked)
                    | (state.IsAutoStartSupported ? 0 : MfGrayed);
                AppendMenuW(hMenu, autoStartFlags, (UIntPtr)CmdToggleAutoStart, "开机自动启动并驻留托盘");
            }

            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdExitApplication, "退出 FinTally");

            int x;
            int y;
            if (anchorWParam != IntPtr.Zero)
            {
                long raw = anchorWParam.ToInt64();
                x = unchecked((short)(raw & 0xFFFF));
                y = unchecked((short)((raw >> 16) & 0xFFFF));
                if (x == 0 && y == 0 && GetCursorPos(out POINT fallbackPt))
                {
                    x = fallbackPt.X;
                    y = fallbackPt.Y;
                }
            }
            else if (GetCursorPos(out POINT pt))
            {
                x = pt.X;
                y = pt.Y;
            }
            else
            {
                x = 0;
                y = 0;
            }

            // Win32 KB135788 标准模式：弹出前先置前消息窗口，弹出后投递 WM_NULL 确保点击外部可靠关闭菜单
            SetForegroundWindow(_messageWindow.Handle);
            uint selectedCmd = TrackPopupMenuEx(
                hMenu,
                TpmReturnCmd | TpmRightButton | TpmNoNotify,
                x,
                y,
                _messageWindow.Handle,
                IntPtr.Zero);
            PostMessageW(_messageWindow.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);

            if (selectedCmd != 0)
            {
                DispatchMenuCommand(selectedCmd);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "显示系统托盘右键菜单失败。");
        }
        finally
        {
            if (hMenu != IntPtr.Zero)
            {
                DestroyMenu(hMenu);
            }
            _isMenuOpen = false;
        }
    }

    private void DispatchMenuCommand(uint commandId)
    {
        _dispatcher.BeginInvoke(() =>
        {
            switch (commandId)
            {
                case CmdOpenMainWindow:
                    OpenMainWindowRequested?.Invoke();
                    break;
                case CmdHideToTray:
                    HideToTrayRequested?.Invoke();
                    break;
                case CmdNavDashboard:
                    if (AppEditionPolicy.IsModuleEnabled("dashboard")) NavigateModuleRequested?.Invoke("dashboard");
                    break;
                case CmdNavPurchase:
                    if (AppEditionPolicy.IsModuleEnabled("purchase")) NavigateModuleRequested?.Invoke("purchase");
                    break;
                case CmdNavMaterial:
                    if (AppEditionPolicy.IsModuleEnabled("material")) NavigateModuleRequested?.Invoke("material");
                    break;
                case CmdNavAccounting:
                    if (AppEditionPolicy.IsModuleEnabled("accounting")) NavigateModuleRequested?.Invoke("accounting");
                    break;
                case CmdNavReconcile:
                    if (AppEditionPolicy.IsModuleEnabled("reconcile")) NavigateModuleRequested?.Invoke("reconcile");
                    break;
                case CmdNavSettings:
                    if (AppEditionPolicy.IsModuleEnabled("settings")) NavigateModuleRequested?.Invoke("settings");
                    break;
                case CmdNavSystem:
                    if (AppEditionPolicy.IsModuleEnabled("system")) NavigateModuleRequested?.Invoke("system");
                    break;
                case CmdToggleAutoStart:
                    if (AppEditionPolicy.AllowTrayAutoStartToggle) ToggleAutoStartRequested?.Invoke();
                    break;
                case CmdExitApplication:
                    ExitApplicationRequested?.Invoke();
                    break;
            }
        });
    }

    private static (IntPtr IconHandle, bool OwnsHandle) LoadTrayIconHandle()
    {
        int cx = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
        int cy = Math.Max(16, GetSystemMetrics(SmCySmIcon));

        // 1. 优先直接从当前可执行文件嵌入的 ApplicationIcon 提取适配当前 DPI 的清晰小图标
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            var icons = new IntPtr[1];
            var iconIds = new uint[1];
            uint extracted = PrivateExtractIconsW(processPath, 0, cx, cy, icons, iconIds, 1, 0);
            if (extracted >= 1 && icons[0] != IntPtr.Zero)
            {
                return (icons[0], true);
            }
        }

        // 2. 回退尝试从程序输出目录加载 Assets\FinTally.ico
        string fallbackIcoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "FinTally.ico");
        if (File.Exists(fallbackIcoPath))
        {
            IntPtr loaded = LoadImageW(IntPtr.Zero, fallbackIcoPath, ImageIcon, cx, cy, LrLoadFromFile);
            if (loaded != IntPtr.Zero)
            {
                return (loaded, true);
            }
        }

        // 3. 最终回退系统默认应用程序图标（共享句柄，不可 DestroyIcon）
        return (LoadIconW(IntPtr.Zero, IdiApplication), false);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..maxLength];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_isRegistered && _messageWindow is not null)
        {
            try
            {
                NOTIFYICONDATA data = CreateBaseIconData();
                Shell_NotifyIconW(NimDelete, ref data);
            }
            catch
            {
                // 忽略退出时的图标清理异常
            }
            finally
            {
                _isRegistered = false;
            }
        }

        if (_messageWindow is not null)
        {
            try
            {
                _messageWindow.RemoveHook(WndProc);
                _messageWindow.Dispose();
            }
            catch
            {
                // 忽略消息窗口销毁异常
            }
            finally
            {
                _messageWindow = null;
            }
        }

        if (_ownsIconHandle && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _ownsIconHandle = false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIconsW(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        [Out] IntPtr[] phicon,
        [Out] uint[] piconid,
        uint nIcons,
        uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst,
        string lpszName,
        uint uType,
        int cxDesired,
        int cyDesired,
        uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(
        IntPtr hMenu,
        uint uFlags,
        int x,
        int y,
        IntPtr hwnd,
        IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
