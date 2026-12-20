using System.IO;
using Microsoft.Win32;
using Serilog;

namespace FinTally.App.Services;

public interface IWindowsAutoStartService
{
    bool IsSupported { get; }
    bool IsEnabled();
    void SetEnabled(bool enabled);
    string? GetRegisteredCommand();
}

/// <summary>
/// 管理当前用户在 Windows 注册表 Run 项中的开机自动启动配置（静默驻留任务栏托盘）。
/// </summary>
public sealed class WindowsAutoStartService : IWindowsAutoStartService
{
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string AppRegistryValueName = "FinTally";
    public const string TrayStartupArgument = "--tray";

    private readonly string? _executablePath;

    public WindowsAutoStartService(string? executablePath = null)
    {
        _executablePath = executablePath ?? ResolveCurrentExecutablePath();
    }

    public bool IsSupported => !string.IsNullOrWhiteSpace(_executablePath)
        && File.Exists(_executablePath)
        && !string.Equals(Path.GetFileName(_executablePath), "dotnet.exe", StringComparison.OrdinalIgnoreCase);

    public string? GetRegisteredCommand()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            return key?.GetValue(AppRegistryValueName) as string;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "读取 Windows 开机自启动注册表项失败。");
            return null;
        }
    }

    public bool IsEnabled()
    {
        string? command = GetRegisteredCommand();
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        string? registeredExe = ExtractExecutablePath(command);
        if (string.IsNullOrWhiteSpace(registeredExe))
        {
            return false;
        }

        // 若任务管理器显式禁用了该启动项，则视为未启用
        if (IsDisabledInTaskManager())
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(_executablePath)
            && string.Equals(registeredExe, _executablePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return File.Exists(registeredExe)
            && string.Equals(Path.GetFileName(registeredExe), "FinTally.App.exe", StringComparison.OrdinalIgnoreCase);
    }

    public void SetEnabled(bool enabled)
    {
        if (enabled && !IsSupported)
        {
            throw new InvalidOperationException("当前运行方式不支持注册开机自启动，请使用已编译的 FinTally.App.exe 启动后再设置。");
        }

        using RegistryKey runKey = Registry.CurrentUser.CreateSubKey(RunRegistrySubKey, writable: true)
            ?? throw new InvalidOperationException("无法打开当前用户的 Windows 启动项注册表键。");

        if (enabled)
        {
            string command = BuildStartupCommand(_executablePath!);
            runKey.SetValue(AppRegistryValueName, command, RegistryValueKind.String);
            ClearTaskManagerDisableOverride();
            Log.Information("已开启开机自动启动并静默驻留任务栏托盘：{Command}", command);
        }
        else
        {
            if (runKey.GetValue(AppRegistryValueName) is not null)
            {
                runKey.DeleteValue(AppRegistryValueName, throwOnMissingValue: false);
            }
            ClearTaskManagerDisableOverride();
            Log.Information("已关闭开机自动启动。");
        }
    }

    public static string BuildStartupCommand(string executablePath)
        => $"\"{executablePath}\" {TrayStartupArgument}";

    public static string? ExtractExecutablePath(string command)
    {
        string trimmed = command.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed[0] == '"')
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            return closingQuote > 1 ? trimmed[1..closingQuote] : null;
        }

        int spaceIndex = trimmed.IndexOf(' ');
        return spaceIndex > 0 ? trimmed[..spaceIndex] : trimmed;
    }

    private static string? ResolveCurrentExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            return processPath;
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "FinTally.App.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private static bool IsDisabledInTaskManager()
    {
        try
        {
            using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedSubKey, writable: false);
            if (approvedKey?.GetValue(AppRegistryValueName) is byte[] raw && raw.Length >= 1)
            {
                // Windows StartupApproved 首字节：0x02/0x06 为启用，奇数（如 0x03/0x07）为禁用
                return (raw[0] & 0x01) == 1;
            }
        }
        catch
        {
            // 忽略读取 StartupApproved 失败
        }

        return false;
    }

    private static void ClearTaskManagerDisableOverride()
    {
        try
        {
            using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedSubKey, writable: true);
            if (approvedKey?.GetValue(AppRegistryValueName) is not null)
            {
                approvedKey.DeleteValue(AppRegistryValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 忽略清理 StartupApproved 失败
        }
    }
}
