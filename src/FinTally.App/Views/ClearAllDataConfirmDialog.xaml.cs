using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FinTally.App.Helpers;
using FinTally.Application.Models;
using FinTally.Application.Services;
using Wpf.Ui.Controls;

namespace FinTally.App.Views;

/// <summary>
/// 清空全部数据第二步确认弹窗：强制要求用户输入完整责任声明方可解锁执行按钮。
/// </summary>
public partial class ClearAllDataConfirmDialog : FluentWindow
{
    private static readonly SolidColorBrush NeutralBrush = CreateFrozenBrush(0x6B, 0x72, 0x80);
    private static readonly SolidColorBrush ErrorBrush = CreateFrozenBrush(0xB9, 0x1C, 0x1C);
    private static readonly SolidColorBrush WarningBrush = CreateFrozenBrush(0xB4, 0x53, 0x09);
    private static readonly SolidColorBrush SuccessBrush = CreateFrozenBrush(0x05, 0x96, 0x69);

    public string ConfirmedPhrase { get; private set; } = string.Empty;

    public ClearAllDataConfirmDialog(SystemDataStatistics stats)
    {
        InitializeComponent();
        WindowBoundsHelper.ApplyWorkAreaSafeBounds(this);

        RequiredPhraseText.Text = SystemMaintenanceService.RequiredClearAllConfirmationPhrase;

        string lockedHint = stats.LockedPurchaseItemCount > 0
            ? $"（其中包含 {stats.LockedPurchaseItemCount} 行已核销锁定记录）"
            : string.Empty;

        ScopeSummaryText.Text =
            $"当前账套共有采购单据 {stats.VoucherCount} 张 / 明细 {stats.PurchaseItemCount} 行{lockedHint}、核算结果 {stats.CalculationCount} 条、物料 {stats.MaterialCount} 种 / 价格规则 {stats.PriceRuleCount} 条、供应商 {stats.SupplierCount} 家（简称 {stats.SupplierAliasCount} 条）、对账会话 {stats.ReconciliationSessionCount} 次（差异底稿 {stats.ReconciliationItemCount} 条）、导入批次 {stats.ImportBatchCount} 批、审计日志 {stats.AuditLogCount} 条。";

        UpdateValidationState();
        Loaded += (_, _) => ConfirmationInputBox.Focus();
    }

    private void ConfirmationInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateValidationState();
    }

    private void UpdateValidationState()
    {
        string input = ConfirmationInputBox.Text ?? string.Empty;
        string expected = SystemMaintenanceService.RequiredClearAllConfirmationPhrase;
        bool isExactMatch = SystemMaintenanceService.IsValidClearAllConfirmationPhrase(input);

        ConfirmButton.IsEnabled = isExactMatch;

        if (string.IsNullOrEmpty(input))
        {
            ValidationHintText.Foreground = NeutralBrush;
            ValidationHintText.FontWeight = FontWeights.Normal;
            ValidationHintText.Text = $"等待输入确认声明（已输入 0 / {expected.Length} 字，请注意使用中文全角逗号“，”）。";
            return;
        }

        if (isExactMatch)
        {
            ValidationHintText.Foreground = SuccessBrush;
            ValidationHintText.FontWeight = FontWeights.SemiBold;
            ValidationHintText.Text = "✓ 责任声明已完全匹配，点击「确认清空全部数据」后将立即执行清空。";
            return;
        }

        if (SystemMaintenanceService.IsValidClearAllConfirmationPhrase(input.Trim()))
        {
            ValidationHintText.Foreground = WarningBrush;
            ValidationHintText.FontWeight = FontWeights.SemiBold;
            ValidationHintText.Text = "检测到输入首尾存在多余空格，请删除多余空格后再确认。";
            return;
        }

        if (input.Contains(','))
        {
            ValidationHintText.Foreground = ErrorBrush;
            ValidationHintText.FontWeight = FontWeights.Normal;
            ValidationHintText.Text = $"检测到英文半角逗号“,”，请改为中文全角逗号“，”（当前已输入 {input.Length} / {expected.Length} 字）。";
            return;
        }

        ValidationHintText.Foreground = ErrorBrush;
        ValidationHintText.FontWeight = FontWeights.Normal;
        ValidationHintText.Text = $"输入内容与要求声明不一致（当前已输入 {input.Length} / {expected.Length} 字），请逐字核对后再试。";
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        string input = ConfirmationInputBox.Text ?? string.Empty;
        if (!SystemMaintenanceService.IsValidClearAllConfirmationPhrase(input))
        {
            System.Windows.MessageBox.Show(
                $"请输入完全一致的责任声明：\n{SystemMaintenanceService.RequiredClearAllConfirmationPhrase}",
                "声明校验未通过",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            ConfirmationInputBox.Focus();
            return;
        }

        ConfirmedPhrase = input;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
