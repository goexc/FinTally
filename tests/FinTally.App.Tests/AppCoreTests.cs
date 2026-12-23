using System.Globalization;
using System.IO;
using System.Windows.Data;
using FinTally.App.Controls;
using FinTally.App.Helpers;
using FinTally.App.Services;

namespace FinTally.App.Tests;

public sealed class AppCoreTests
{
    [Fact]
    public void TaxRatePercentConverter_FormatsFractionalRatesAccurately()
    {
        var converter = new TaxRatePercentConverter();

        Assert.Equal("13%", converter.Convert(0.13m, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("1.5%", converter.Convert(0.015m, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("0%", converter.Convert(0m, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("3.25%", converter.Convert(0.0325m, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal(string.Empty, converter.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));

        Assert.Equal(0.015m, converter.ConvertBack("1.5%", typeof(decimal), null, CultureInfo.InvariantCulture));
        Assert.Equal(Binding.DoNothing, converter.ConvertBack("1", typeof(decimal), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void WindowBoundsHelper_ClampsOversizedDialogsToSmallWorkAreas()
    {
        // 模拟 1366x768 @ 125% DPI => 1092x582 DIPs 工作区
        var (minW, minH, w, h) = WindowBoundsHelper.ComputeSafeBounds(
            desiredMinWidth: 980,
            desiredMinHeight: 620,
            desiredWidth: 1150,
            desiredHeight: 760,
            workAreaWidth: 1092,
            workAreaHeight: 582,
            margin: 16);

        Assert.Equal(980, minW);
        Assert.Equal(566, minH);
        Assert.Equal(1076, w);
        Assert.Equal(566, h);

        // 模拟常规 1920x1080 @ 100% DPI => 不压缩原始期望尺寸
        var normal = WindowBoundsHelper.ComputeSafeBounds(980, 620, 1150, 760, 1920, 1040, 16);
        Assert.Equal((980d, 620d, 1150d, 760d), normal);
    }

    [Fact]
    public void SingleInstanceCoordinator_IsolatesByCanonicalPath_AndAcquiresGlobalMutex()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"FinTallySI_{Guid.NewGuid():N}");
        string dbPathA = Path.Combine(tempRoot, "a", "fintally.db");
        string dbPathASame = Path.Combine(tempRoot, "a", "..", "a", "FINTALLY.DB");
        string dbPathB = Path.Combine(tempRoot, "b", "fintally.db");

        using SingleInstanceCoordinator primary = SingleInstanceCoordinator.Acquire(dbPathA);
        Assert.True(primary.IsPrimaryInstance);

        using SingleInstanceCoordinator duplicate = SingleInstanceCoordinator.Acquire(dbPathASame);
        Assert.False(duplicate.IsPrimaryInstance);

        using SingleInstanceCoordinator otherDb = SingleInstanceCoordinator.Acquire(dbPathB);
        Assert.True(otherDb.IsPrimaryInstance);

        bool signaled = false;
        using var signalArrived = new ManualResetEventSlim(false);
        primary.StartListeningForActivation(() =>
        {
            signaled = true;
            signalArrived.Set();
        });

        Assert.True(duplicate.SignalPrimaryInstanceToActivate());
        Assert.True(signalArrived.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(signaled);
    }

    [Fact]
    public void WindowsAutoStartService_QuotesAndExtractsPathsCorrectly()
    {
        string exe = @"C:\Program Files\FinTally\FinTally.App.exe";
        string cmd = WindowsAutoStartService.BuildStartupCommand(exe);
        Assert.Equal($"\"{exe}\" --tray", cmd);
        Assert.Equal(exe, WindowsAutoStartService.ExtractExecutablePath(cmd));
        Assert.Equal(@"D:\App\FinTally.App.exe", WindowsAutoStartService.ExtractExecutablePath(@"D:\App\FinTally.App.exe --tray"));
        Assert.Null(WindowsAutoStartService.ExtractExecutablePath("   "));
    }

    [Fact]
    public void DeferScope_ExecutesDisposeActionExactlyOnce()
    {
        int count = 0;
        var scope = new DeferScope(() => count++);
        scope.Dispose();
        scope.Dispose();
        Assert.Equal(1, count);
    }

    [Fact]
    public void TaskSafeRunner_CatchesFaultedTask_AndReportsErrorMessage()
    {
        string? captured = null;
        using var done = new ManualResetEventSlim(false);

        TaskSafeRunner.FireAndForget(
            Task.FromException(new InvalidOperationException("模拟故障")),
            "测试异步任务",
            msg =>
            {
                captured = msg;
                done.Set();
            });

        Assert.True(done.Wait(TimeSpan.FromSeconds(2)));
        Assert.NotNull(captured);
        Assert.Contains("测试异步任务失败", captured);
        Assert.Contains("模拟故障", captured);
    }

    [Fact]
    public void AppEditionPolicy_AndPriceTrendColorPalette_AreDeterministic()
    {
        Assert.True(AppEditionPolicy.IsModuleEnabled("dashboard"));
        Assert.True(AppEditionPolicy.IsModuleEnabled("purchase"));
        Assert.True(AppEditionPolicy.IsModuleEnabled("material"));
        Assert.False(AppEditionPolicy.IsModuleEnabled("unknown_module"));

        string c1 = PriceTrendColorPalette.GetHex(101);
        string c2 = PriceTrendColorPalette.GetHex(101);
        Assert.Equal(c1, c2);
        Assert.Same(PriceTrendColorPalette.GetFrozenBrush(101), PriceTrendColorPalette.GetFrozenBrush(101));
    }
}
