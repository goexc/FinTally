using System.Windows;

namespace FinTally.App.Helpers;

/// <summary>
/// 窗口工作区安全边界钳制辅助类：
/// 在 1366×768 或 125%/150% 高 DPI 缩放环境下自动收缩窗口最小尺寸与初始尺寸至当前可见工作区内，
/// 防止弹窗底部确认/取消按钮被任务栏遮挡或无法手动缩放。
/// </summary>
public static class WindowBoundsHelper
{
    public static void ApplyWorkAreaSafeBounds(Window window, double margin = 16.0)
    {
        ClampToCurrentWorkArea(window, margin);
        window.DpiChanged += (_, _) => ClampToCurrentWorkArea(window, margin);
    }

    internal static (double MinWidth, double MinHeight, double Width, double Height) ComputeSafeBounds(
        double desiredMinWidth,
        double desiredMinHeight,
        double desiredWidth,
        double desiredHeight,
        double workAreaWidth,
        double workAreaHeight,
        double margin = 16.0)
    {
        if (workAreaWidth <= 0 || workAreaHeight <= 0)
        {
            return (desiredMinWidth, desiredMinHeight, desiredWidth, desiredHeight);
        }

        double maxUsableW = Math.Max(320.0, workAreaWidth - margin);
        double maxUsableH = Math.Max(240.0, workAreaHeight - margin);

        double safeMinW = Math.Min(desiredMinWidth, maxUsableW);
        double safeMinH = Math.Min(desiredMinHeight, maxUsableH);
        double safeW = Math.Min(desiredWidth, maxUsableW);
        double safeH = Math.Min(desiredHeight, maxUsableH);

        return (safeMinW, safeMinH, safeW, safeH);
    }

    private static void ClampToCurrentWorkArea(Window window, double margin)
    {
        Rect workArea = SystemParameters.WorkArea;
        if (workArea.Width <= 0 || workArea.Height <= 0)
        {
            return;
        }

        (double safeMinW, double safeMinH, double safeW, double safeH) = ComputeSafeBounds(
            window.MinWidth,
            window.MinHeight,
            double.IsNaN(window.Width) ? window.ActualWidth : window.Width,
            double.IsNaN(window.Height) ? window.ActualHeight : window.Height,
            workArea.Width,
            workArea.Height,
            margin);

        if (window.MinWidth > safeMinW)
        {
            window.MinWidth = safeMinW;
        }

        if (window.MinHeight > safeMinH)
        {
            window.MinHeight = safeMinH;
        }

        if (!double.IsNaN(window.Width) && window.Width > safeW)
        {
            window.Width = safeW;
        }

        if (!double.IsNaN(window.Height) && window.Height > safeH)
        {
            window.Height = safeH;
        }

        double maxLeft = workArea.Left + Math.Max(0, workArea.Width - window.Width);
        double maxTop = workArea.Top + Math.Max(0, workArea.Height - window.Height);
        if (!double.IsNaN(window.Left) && window.Left > maxLeft)
        {
            window.Left = maxLeft;
        }

        if (!double.IsNaN(window.Top) && window.Top > maxTop)
        {
            window.Top = maxTop;
        }
    }
}
