using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FinTally.Application.Models;
using Microsoft.Win32;
using Serilog;

namespace FinTally.App.Services;

public sealed record ExportedFileActionResult(
    bool RevealedInExplorer,
    bool OpenedWithApp,
    string? OpenedByAppName,
    string StatusSuffix);

public interface IExportedFileOpener
{
    /// <summary>
    /// 导出或下载文件完成后统一执行：
    /// 1. 无论是否打开文件，始终调用 Windows 资源管理器打开所在文件夹并高亮选中该文件；
    /// 2. 当 allowAutoOpen 为 true 且系统设置开启「导出后自动打开」时，优先调用系统默认关联程序，
    ///    若未配置默认关联则检索主机已安装的 Microsoft Excel / WPS 表格 / LibreOffice 自动打开；
    /// 3. 返回面向状态栏展示的中文结果提示（绝不向外抛出异常影响导出主流程）。
    /// </summary>
    Task<ExportedFileActionResult> HandleExportedFileAsync(
        string filePath,
        bool allowAutoOpen = true,
        CancellationToken ct = default);
}

public sealed class WindowsExportedFileOpener : IExportedFileOpener
{
    private const uint AssocfNone = 0x00000000;
    private const uint AssocstrExecutable = 2;
    private const uint AssocstrFriendlyAppName = 4;

    private static readonly HashSet<string> SpreadsheetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx", ".xls", ".xlsm", ".csv"
    };

    private static readonly HashSet<string> NonAppFallbackExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "openwith.exe",
        "rundll32.exe",
        "explorer.exe",
        "shell32.dll"
    };

    private readonly ExportBehaviorOptions _exportOptions;

    public WindowsExportedFileOpener(ExportBehaviorOptions exportOptions)
    {
        _exportOptions = exportOptions;
    }

    public Task<ExportedFileActionResult> HandleExportedFileAsync(
        string filePath,
        bool allowAutoOpen = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Task.FromResult(new ExportedFileActionResult(false, false, null, string.Empty));
        }

        return Task.Run(() => HandleInternal(filePath, allowAutoOpen, ct), ct);
    }

    private ExportedFileActionResult HandleInternal(string filePath, bool allowAutoOpen, CancellationToken ct)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "解析导出文件绝对路径失败：{FilePath}", filePath);
            return new ExportedFileActionResult(false, false, null, "（文件已保存）");
        }

        if (!File.Exists(fullPath))
        {
            return new ExportedFileActionResult(false, false, null, string.Empty);
        }

        // 1. 始终打开资源管理器并高亮选中导出的文件（先拉起资源管理器，以便后续打开的 Office/WPS 窗口保持置前）
        bool revealed = TryRevealInExplorer(fullPath);

        bool shouldAutoOpen = allowAutoOpen && _exportOptions.AutoOpenExportedFile && !ct.IsCancellationRequested;
        if (!shouldAutoOpen)
        {
            string suffix = revealed
                ? "（已在资源管理器打开文件夹并高亮选中文件）"
                : "（文件已保存）";
            return new ExportedFileActionResult(revealed, false, null, suffix);
        }

        // 2. 尝试通过系统默认关联或主机已安装的 Office / WPS / LibreOffice 打开文件
        (bool opened, string? appName) = TryOpenWithHostApp(fullPath);

        string statusSuffix = (revealed, opened, string.IsNullOrWhiteSpace(appName)) switch
        {
            (true, true, false) => $"（已定位文件夹，并调用 {appName} 打开）",
            (true, true, true) => "（已定位文件夹并自动打开文件）",
            (true, false, _) => "（已在资源管理器高亮定位文件；未检测到可用的默认程序或 Office/WPS，请手动打开）",
            (false, true, false) => $"（已调用 {appName} 打开）",
            (false, true, true) => "（已自动打开文件）",
            _ => "（文件已保存，请前往保存目录手动打开）"
        };

        return new ExportedFileActionResult(revealed, opened, appName, statusSuffix);
    }

    private static bool TryRevealInExplorer(string fullPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = false
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "调用资源管理器高亮定位导出文件失败：{FilePath}", fullPath);
            return false;
        }
    }

    private static (bool Opened, string? AppName) TryOpenWithHostApp(string fullPath)
    {
        string ext = Path.GetExtension(fullPath);
        bool isSpreadsheet = SpreadsheetExtensions.Contains(ext);

        // 第一层：预检 Windows 默认文件关联并使用 Shell 默认方式打开
        (string? defaultExe, string? friendlyName) = QueryDefaultFileAssociation(ext);
        bool hasUsableDefaultAssoc = HasUsableAssociation(defaultExe, friendlyName, isSpreadsheet);

        if (hasUsableDefaultAssoc)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = fullPath,
                    UseShellExecute = true
                });

                string? displayName = ResolveFriendlyAppDisplayName(friendlyName, defaultExe);
                Log.Information("已通过系统默认关联程序打开导出文件：{FilePath}（程序={AppName}）", fullPath, displayName ?? "默认程序");
                return (true, displayName);
            }
            catch (Win32Exception ex)
            {
                Log.Warning(ex, "系统默认关联程序打开失败，准备回退检索主机程序：{FilePath}", fullPath);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "系统默认方式打开导出文件异常：{FilePath}", fullPath);
            }
        }

        // 第二层：对于表格文件，主动检索主机已安装的 Microsoft Excel / WPS 表格 / LibreOffice
        if (isSpreadsheet)
        {
            (string ExecutablePath, string DisplayName)? detected = FindInstalledSpreadsheetApp();
            if (detected is not null)
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = detected.Value.ExecutablePath,
                        Arguments = $"\"{fullPath}\"",
                        UseShellExecute = false
                    });
                    Log.Information(
                        "未检测到有效默认关联，已自动检索并调用 {AppName} ({ExePath}) 打开文件：{FilePath}",
                        detected.Value.DisplayName,
                        detected.Value.ExecutablePath,
                        fullPath);
                    return (true, detected.Value.DisplayName);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "调用检索到的表格程序 {AppName} 打开文件失败：{FilePath}", detected.Value.DisplayName, fullPath);
                }
            }
        }

        return (false, null);
    }

    private static bool HasUsableAssociation(string? executablePath, string? friendlyName, bool isSpreadsheet)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string exeName = Path.GetFileName(executablePath.Trim().Trim('"'));
            if (NonAppFallbackExecutables.Contains(exeName))
            {
                return false;
            }

            if (File.Exists(executablePath.Trim().Trim('"')))
            {
                return true;
            }
        }

        // Windows 10/11 部分 UWP/商店应用（如「照片」、商店版 Office）可能仅返回 FriendlyAppName 而不直接返回传统 exe 路径
        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            string trimmed = friendlyName.Trim();
            if (!trimmed.Contains("OpenWith", StringComparison.OrdinalIgnoreCase)
                && !trimmed.Contains("选择应用", StringComparison.OrdinalIgnoreCase))
            {
                if (!isSpreadsheet)
                {
                    return true;
                }

                // 表格文件仅认可明确为表格/办公套件的 UWP 名称
                return trimmed.Contains("Excel", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("WPS", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("Kingsoft", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("Calc", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("表格", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static string? ResolveFriendlyAppDisplayName(string? friendlyName, string? executablePath)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string exe = Path.GetFileName(executablePath.Trim().Trim('"')).ToLowerInvariant();
            if (exe == "excel.exe") return "Microsoft Excel";
            if (exe is "et.exe" or "wps.exe" or "ksolaunch.exe") return "WPS 表格";
            if (exe == "scalc.exe") return "LibreOffice Calc";
        }

        if (!string.IsNullOrWhiteSpace(friendlyName))
        {
            return friendlyName.Trim();
        }

        return null;
    }

    private static (string? ExecutablePath, string? FriendlyName) QueryDefaultFileAssociation(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return (null, null);
        }

        string? exe = QueryAssocString(extension, AssocstrExecutable);
        string? friendly = QueryAssocString(extension, AssocstrFriendlyAppName);
        return (exe, friendly);
    }

    private static string? QueryAssocString(string extension, uint assocStr)
    {
        try
        {
            uint length = 0;
            _ = AssocQueryStringW(AssocfNone, assocStr, extension, "open", null, ref length);
            if (length == 0 || length > 2048)
            {
                return null;
            }

            var sb = new StringBuilder((int)length);
            uint hr = AssocQueryStringW(AssocfNone, assocStr, extension, "open", sb, ref length);
            if (hr == 0 && sb.Length > 0)
            {
                return sb.ToString().Trim();
            }
        }
        catch
        {
            // 忽略关联查询异常，回退注册表与路径扫描
        }

        return null;
    }

    private static (string ExecutablePath, string DisplayName)? FindInstalledSpreadsheetApp()
    {
        // 1. 检索 Windows 注册表 App Paths（兼顾 64 位/32 位视图与当前用户/本机安装）
        (string KeyName, string DisplayName)[] appPathCandidates =
        [
            ("excel.exe", "Microsoft Excel"),
            ("et.exe", "WPS 表格"),
            ("wps.exe", "WPS Office"),
            ("scalc.exe", "LibreOffice Calc")
        ];

        foreach ((string keyName, string displayName) in appPathCandidates)
        {
            string? path = TryReadAppPathFromRegistry(keyName);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return (path, displayName);
            }
        }

        // 2. 检索 WPS 专属安装注册表项（Kingsoft Office）
        string? wpsFromReg = TryFindWpsFromKingsoftRegistry();
        if (!string.IsNullOrWhiteSpace(wpsFromReg) && File.Exists(wpsFromReg))
        {
            return (wpsFromReg, "WPS 表格");
        }

        // 3. 检索常见安装目录（Microsoft Office / WPS 免管理员用户目录 / LibreOffice）
        string? excelPath = FindFirstExistingFile(BuildMicrosoftExcelProbePaths());
        if (!string.IsNullOrWhiteSpace(excelPath))
        {
            return (excelPath, "Microsoft Excel");
        }

        string? wpsPath = FindWpsExecutableInCommonFolders();
        if (!string.IsNullOrWhiteSpace(wpsPath))
        {
            return (wpsPath, "WPS 表格");
        }

        string? calcPath = FindFirstExistingFile(BuildLibreOfficeProbePaths());
        if (!string.IsNullOrWhiteSpace(calcPath))
        {
            return (calcPath, "LibreOffice Calc");
        }

        return null;
    }

    private static string? TryReadAppPathFromRegistry(string exeFileName)
    {
        string subKeyPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeFileName}";
        RegistryHive[] hives = [RegistryHive.CurrentUser, RegistryHive.LocalMachine];
        RegistryView[] views = [RegistryView.Registry64, RegistryView.Registry32];

        foreach (RegistryHive hive in hives)
        {
            foreach (RegistryView view in views)
            {
                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using RegistryKey? key = baseKey.OpenSubKey(subKeyPath);
                    string? raw = key?.GetValue(null) as string;
                    string? normalized = NormalizeExecutablePath(raw);
                    if (!string.IsNullOrWhiteSpace(normalized) && File.Exists(normalized))
                    {
                        return normalized;
                    }
                }
                catch
                {
                    // 忽略无权限读取的注册表分支
                }
            }
        }

        return null;
    }

    private static string? TryFindWpsFromKingsoftRegistry()
    {
        (RegistryHive Hive, string SubKey, string ValueName)[] probes =
        [
            (RegistryHive.CurrentUser, @"Software\Kingsoft\Office\6.0\common", "InstallRoot"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Kingsoft\Office\6.0\common", "InstallRoot"),
            (RegistryHive.CurrentUser, @"Software\Kingsoft\Office\6.0\et", "InstallRoot"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Kingsoft\Office\6.0\et", "InstallRoot")
        ];

        RegistryView[] views = [RegistryView.Registry64, RegistryView.Registry32];
        foreach ((RegistryHive hive, string subKey, string valueName) in probes)
        {
            foreach (RegistryView view in views)
            {
                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using RegistryKey? key = baseKey.OpenSubKey(subKey);
                    string? root = key?.GetValue(valueName) as string;
                    if (string.IsNullOrWhiteSpace(root)) continue;

                    string trimmedRoot = root.Trim().Trim('"');
                    string? found = FindFirstExistingFile(
                    [
                        Path.Combine(trimmedRoot, "office6", "et.exe"),
                        Path.Combine(trimmedRoot, "et.exe"),
                        Path.Combine(trimmedRoot, "ksolaunch.exe")
                    ]);
                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        return found;
                    }
                }
                catch
                {
                    // 忽略注册表读取异常
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> BuildMicrosoftExcelProbePaths()
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        string[] relativePaths =
        [
            @"Microsoft Office\root\Office16\EXCEL.EXE",
            @"Microsoft Office\Office16\EXCEL.EXE",
            @"Microsoft Office\root\Office15\EXCEL.EXE",
            @"Microsoft Office\Office15\EXCEL.EXE",
            @"Microsoft Office\Office14\EXCEL.EXE"
        ];

        foreach (string root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (string rel in relativePaths)
            {
                yield return Path.Combine(root, rel);
            }
        }
    }

    private static string? FindWpsExecutableInCommonFolders()
    {
        string[] baseDirs =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kingsoft", "WPS Office"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Kingsoft", "WPS Office"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Kingsoft", "WPS Office")
        ];

        foreach (string dir in baseDirs.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // 优先定位版本目录下的 office6\et.exe（按最新版本号降序）
            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(dir).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string etExe = Path.Combine(subDir, "office6", "et.exe");
                    if (File.Exists(etExe))
                    {
                        return etExe;
                    }
                }
            }
            catch
            {
                // 忽略目录枚举异常
            }

            string directEt = Path.Combine(dir, "office6", "et.exe");
            if (File.Exists(directEt))
            {
                return directEt;
            }

            string launcher = Path.Combine(dir, "ksolaunch.exe");
            if (File.Exists(launcher))
            {
                return launcher;
            }
        }

        return null;
    }

    private static IEnumerable<string> BuildLibreOfficeProbePaths()
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        ];

        foreach (string root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            yield return Path.Combine(root, "LibreOffice", "program", "scalc.exe");
        }
    }

    private static string? FindFirstExistingFile(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static string? NormalizeExecutablePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint AssocQueryStringW(
        uint flags,
        uint str,
        string pszAssoc,
        string? pszExtra,
        [Out] StringBuilder? pszOut,
        ref uint pcchOut);
}
