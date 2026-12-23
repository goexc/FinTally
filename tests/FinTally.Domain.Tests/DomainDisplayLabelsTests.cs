using FinTally.Domain.Enums;

namespace FinTally.Domain.Tests;

public sealed class DomainDisplayLabelsTests
{
    [Fact]
    public void AllCalcStatuses_MapToExplicitChineseLabels()
    {
        Assert.Equal("待核算", CalcStatus.Pending.ToDisplayText());
        Assert.Equal("已核算", CalcStatus.Calculated.ToDisplayText());
        Assert.Equal("缺物料档案", CalcStatus.MissingMaterial.ToDisplayText());
        Assert.Equal("批准单价为空", CalcStatus.MissingPrice.ToDisplayText());
        Assert.Equal("缺送货重量", CalcStatus.MissingWeight.ToDisplayText());
        Assert.Equal("周期无有效价", CalcStatus.NoValidPrice.ToDisplayText());
        Assert.Equal("月内多价冲突", CalcStatus.ConflictPrice.ToDisplayText());
        Assert.Equal("计价模式不匹配", CalcStatus.PricingModeMismatch.ToDisplayText());

        foreach (CalcStatus status in Enum.GetValues<CalcStatus>())
        {
            string label = status.ToDisplayText();
            Assert.False(string.IsNullOrWhiteSpace(label));
            Assert.NotEqual(status.ToString(), label);
            Assert.DoesNotContain("未知", label);
        }
    }

    [Fact]
    public void AllOtherDomainEnums_MapToNonFallbackChineseLabels()
    {
        foreach (PricingMode v in Enum.GetValues<PricingMode>())
        {
            Assert.DoesNotContain("未知", v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToShortDisplayText());
        }

        foreach (BatchType v in Enum.GetValues<BatchType>())
        {
            Assert.DoesNotContain("未知", v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToDisplayText());
        }

        foreach (BatchStatus v in Enum.GetValues<BatchStatus>())
        {
            Assert.DoesNotContain("未知", v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToDisplayText());
        }

        foreach (ReconciliationSessionStatus v in Enum.GetValues<ReconciliationSessionStatus>())
        {
            Assert.DoesNotContain("未知", v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToDisplayText());
        }

        foreach (ReconcileMatchStatus v in Enum.GetValues<ReconcileMatchStatus>())
        {
            Assert.DoesNotContain("未知", v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToDisplayText());
        }

        foreach (ImportRowBucket v in Enum.GetValues<ImportRowBucket>())
        {
            Assert.DoesNotContain("未知", v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToDisplayText());
        }

        foreach (PriceMatchSource v in Enum.GetValues<PriceMatchSource>())
        {
            Assert.DoesNotContain("未知", v.ToDisplayText());
            Assert.NotEqual(v.ToString(), v.ToDisplayText());
        }
    }

    [Fact]
    public void AuditActionTypesAndBackupReasons_MapToChineseLabels()
    {
        Assert.Equal("执行财务核算", DomainDisplayLabels.FormatAuditActionType("ACCOUNTING_RUN"));
        Assert.Equal("采购开单导入", DomainDisplayLabels.FormatAuditActionType("IMPORT_PURCHASE"));
        Assert.Equal("确认核销锁定", DomainDisplayLabels.FormatAuditActionType("RECONCILE_CONFIRM"));
        Assert.Equal("更新系统设置", DomainDisplayLabels.FormatAuditActionType("SETTINGS_UPDATE"));
        Assert.Equal("清空系统全部数据", DomainDisplayLabels.FormatAuditActionType("SYSTEM_CLEAR_ALL_DATA"));
        Assert.Equal("看板快捷热备份", DomainDisplayLabels.FormatBackupReason("DashboardQuickBackup"));
        Assert.Equal("手动创建热备份", DomainDisplayLabels.FormatBackupReason("ManualBackup"));
        Assert.Equal("清空全部数据前自动安全快照", DomainDisplayLabels.FormatBackupReason("PreClearAllDataSafety"));
        Assert.Equal("撤销采购批次前自动备份", DomainDisplayLabels.FormatBackupReason("BeforeRevert_IMP-20261220"));
    }
}
