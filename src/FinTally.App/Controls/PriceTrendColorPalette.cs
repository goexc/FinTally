using System.Collections.Concurrent;
using System.Windows.Media;

namespace FinTally.App.Controls;

/// <summary>
/// 物料价格走势图高对比度 Fluent 语义色板（供图表线条、散点与外部图例芯片共享，内置冻结画刷与画笔缓存以避免缩放重绘抖动与 GC 压力）。
/// </summary>
public static class PriceTrendColorPalette
{
    private static readonly string[] HexColors =
    [
        "#2563EB", // 钴蓝
        "#059669", // 翡翠绿
        "#D97706", // 琥珀金
        "#7C3AED", // 紫罗兰
        "#DC2626", // 绯红
        "#0891B2", // 湖青
        "#DB2777", // 玫瑰粉
        "#4F46E5", // 靛蓝
        "#65A30D", // 橄榄绿
        "#EA580C"  // 暖橙
    ];

    private static readonly ConcurrentDictionary<(int Index, int OpacityMilli), SolidColorBrush> BrushCache = new();
    private static readonly ConcurrentDictionary<(int Index, int OpacityMilli, int ThicknessDeci, bool Dashed, bool RoundCap), Pen> PenCache = new();
    private static readonly DashStyle StepDashStyle = CreateFrozenDashStyle(3, 2);

    public static string GetHex(int colorIndex)
    {
        int safe = ((colorIndex % HexColors.Length) + HexColors.Length) % HexColors.Length;
        return HexColors[safe];
    }

    public static Color GetColor(int colorIndex) =>
        (Color)ColorConverter.ConvertFromString(GetHex(colorIndex));

    public static SolidColorBrush GetFrozenBrush(int colorIndex, double opacity = 1.0)
    {
        int safeIdx = ((colorIndex % HexColors.Length) + HexColors.Length) % HexColors.Length;
        int opMilli = (int)Math.Clamp(Math.Round(opacity * 1000.0, MidpointRounding.AwayFromZero), 0, 1000);

        return BrushCache.GetOrAdd((safeIdx, opMilli), static key =>
        {
            Color c = GetColor(key.Index);
            if (key.OpacityMilli < 1000)
            {
                double scaledAlpha = c.A * key.OpacityMilli / 1000.0;
                byte alpha = (byte)Math.Clamp(
                    Math.Round(scaledAlpha, MidpointRounding.AwayFromZero),
                    0,
                    255);
                c = Color.FromArgb(alpha, c.R, c.G, c.B);
            }

            var brush = new SolidColorBrush(c);
            brush.Freeze();
            return brush;
        });
    }

    public static Pen GetFrozenPen(
        int colorIndex,
        double thickness,
        double opacity = 1.0,
        bool dashed = false,
        bool roundCap = false)
    {
        int safeIdx = ((colorIndex % HexColors.Length) + HexColors.Length) % HexColors.Length;
        int opMilli = (int)Math.Clamp(Math.Round(opacity * 1000.0, MidpointRounding.AwayFromZero), 0, 1000);
        int thickDeci = (int)Math.Clamp(Math.Round(thickness * 10.0, MidpointRounding.AwayFromZero), 1, 200);

        return PenCache.GetOrAdd((safeIdx, opMilli, thickDeci, dashed, roundCap), static key =>
        {
            SolidColorBrush brush = GetFrozenBrush(key.Index, key.OpacityMilli / 1000.0);
            var pen = new Pen(brush, key.ThicknessDeci / 10.0);
            if (key.Dashed)
            {
                pen.DashStyle = StepDashStyle;
            }
            if (key.RoundCap)
            {
                pen.StartLineCap = PenLineCap.Round;
                pen.EndLineCap = PenLineCap.Round;
            }
            pen.Freeze();
            return pen;
        });
    }

    private static DashStyle CreateFrozenDashStyle(params double[] dashes)
    {
        var style = new DashStyle(dashes, 0);
        style.Freeze();
        return style;
    }
}
