namespace FinTally.Domain.Enums;

/// <summary>
/// 领域枚举与系统动作代码的统一中文展示映射（UI 界面、审计日志与 Excel 导出共用单一口径）。
/// </summary>
public static class DomainDisplayLabels
{
    public static string ToDisplayText(this CalcStatus status) => status switch
    {
        CalcStatus.Pending => "待核算",
        CalcStatus.Calculated => "已核算",
        CalcStatus.MissingMaterial => "缺物料档案",
        CalcStatus.MissingPrice => "批准单价为空",
        CalcStatus.MissingWeight => "缺送货重量",
        CalcStatus.NoValidPrice => "周期无有效价",
        CalcStatus.ConflictPrice => "月内多价冲突",
        CalcStatus.PricingModeMismatch => "计价模式不匹配",
        _ => "未知状态"
    };

    public static string ToDisplayText(this PricingMode mode) => mode switch
    {
        PricingMode.WeightCappedKg => "公斤封顶计价",
        PricingMode.FixedUnitPrice => "按件固定含税价",
        _ => "未知计价方式"
    };

    public static string ToShortDisplayText(this PricingMode mode) => mode switch
    {
        PricingMode.WeightCappedKg => "按公斤",
        PricingMode.FixedUnitPrice => "按数量",
        _ => "随物料"
    };

    public static string ToDisplayText(this BatchType batchType) => batchType switch
    {
        BatchType.Purchase => "采购开单",
        BatchType.Material => "物料价格",
        _ => "未知类型"
    };

    public static string ToDisplayText(this BatchStatus status) => status switch
    {
        BatchStatus.Active => "生效中",
        BatchStatus.Reverted => "已撤销",
        _ => "未知状态"
    };

    public static string ToDisplayText(this PriceMatchSource source) => source switch
    {
        PriceMatchSource.RefDocMonth => "引用单号年月",
        PriceMatchSource.DocDate => "单据日期",
        PriceMatchSource.Manual => "人工指定",
        _ => "未知来源"
    };

    public static string ToDisplayText(this ReconcileStatus status) => status switch
    {
        ReconcileStatus.Unreconciled => "未对账",
        ReconcileStatus.Matched => "完全一致",
        ReconcileStatus.MatchedTolerance => "尾差通过",
        ReconcileStatus.Discrepancy => "存在差异",
        _ => "未知状态"
    };

    public static string ToDisplayText(this ReconcileMatchType matchType) => matchType switch
    {
        ReconcileMatchType.ExactKey => "精确键",
        ReconcileMatchType.FallbackKey => "降级键",
        ReconcileMatchType.Unmatched => "未匹配",
        _ => "未知匹配"
    };

    public static string ToDisplayText(this ReconcileMatchStatus status) => status switch
    {
        ReconcileMatchStatus.Matched => "完全一致",
        ReconcileMatchStatus.MatchedTolerance => "尾差通过",
        ReconcileMatchStatus.QtyDiff => "数量不符",
        ReconcileMatchStatus.WeightDiff => "送货重不符",
        ReconcileMatchStatus.DeviationDiff => "偏差重不符",
        ReconcileMatchStatus.PriceOrAmountDiff => "单价/金额不符",
        ReconcileMatchStatus.SupplierOnly => "供应商多出",
        ReconcileMatchStatus.InternalOnly => "我方多出",
        ReconcileMatchStatus.DuplicateInFile => "文件内重复",
        _ => "未知状态"
    };

    public static string ToDisplayText(this ImportRowBucket bucket) => bucket switch
    {
        ImportRowBucket.New => "新增",
        ImportRowBucket.Duplicate => "重复跳过",
        ImportRowBucket.Conflict => "变更冲突",
        ImportRowBucket.Invalid => "异常阻断",
        _ => "未知状态"
    };

    public static string ToDisplayText(this ReconciliationSessionStatus status) => status switch
    {
        ReconciliationSessionStatus.Draft => "待核销",
        ReconciliationSessionStatus.Confirmed => "已核销锁定",
        _ => "未知状态"
    };

    public static string ToDisplayText(this PriceTrendMetric metric) => metric switch
    {
        PriceTrendMetric.UnitGrossPrice => "单件基准含税价 (元/件)",
        PriceTrendMetric.UnitNetPrice => "单件基准未税价 (元/件)",
        PriceTrendMetric.RawKgGrossPrice => "原始公斤含税价 (元/kg)",
        _ => "未知口径"
    };

    public static string ToUnitLabel(this PriceTrendMetric metric) => metric switch
    {
        PriceTrendMetric.UnitGrossPrice => "元/件（含税）",
        PriceTrendMetric.UnitNetPrice => "元/件（未税）",
        PriceTrendMetric.RawKgGrossPrice => "元/kg（含税）",
        _ => "元"
    };

    public static string ToDisplayText(this SettlementDeviationKind kind) => kind switch
    {
        SettlementDeviationKind.ExactBaseline => "按基准价结算",
        SettlementDeviationKind.OverweightCapped => "超重按图重封顶",
        SettlementDeviationKind.UnderweightDiscount => "送货偏轻低于封顶价",
        _ => "未知"
    };

    public static string FormatAuditActionType(string? actionType) => (actionType?.Trim().ToUpperInvariant()) switch
    {
        "IMPORT_PURCHASE" => "采购开单导入",
        "REVERT_BATCH" => "撤销采购批次",
        "EXPORT_FORMAT_A" => "导出标准采购开单",
        "IMPORT_MATERIAL" => "物料价格导入",
        "MATERIAL_RULE_UPDATE" => "编辑价格规则",
        "MATERIAL_RULE_VOID" => "作废价格规则",
        "MATERIAL_RULE_RESTORE" => "恢复价格规则",
        "MATERIAL_RULE_DELETE" => "删除价格规则",
        "REVERT_MATERIAL_BATCH" => "撤销物料批次",
        "ACCOUNTING_RUN" => "执行财务核算",
        "UPDATE_WEIGHT" => "补录送货重量",
        "BATCH_UPDATE_WEIGHT" => "批量补录重量",
        "UPDATE_INVOICE" => "更新发票号",
        "MANUAL_PRICE_RESOLVE" => "人工裁决价格",
        "EXPORT_ACCOUNTING_FORMAT_A" => "核算导出标准采购开单",
        "EXPORT_ACCOUNTING_FLAT" => "导出核算汇总",
        "RECONCILE_RUN" => "执行供应商对账",
        "RECONCILE_CONFIRM" => "确认核销锁定",
        "RECONCILE_UNCONFIRM" => "反核销解锁",
        "RECONCILE_EXPORT" => "导出对账报告",
        "RECONCILE_NOTE" => "保存差异备注",
        "SUPPLIER_CREATE" => "新增供应商",
        "SUPPLIER_ALIAS" => "绑定供应商简称",
        "SUPPLIER_ALIAS_REMOVE" => "解除供应商简称",
        "SUPPLIER_MERGE" => "合并重复供应商",
        "BACKUP" => "创建热备份",
        "RESTORE" => "恢复数据库备份",
        "BACKUP_PIN" => "锁定重要备份",
        "BACKUP_UNPIN" => "解除备份锁定",
        "BACKUP_EXPORT" => "导出账套快照",
        "BACKUP_MIRROR_SYNC" => "同步镜像备份",
        "SETTINGS_UPDATE" => "更新系统设置",
        "STORAGE_MIGRATE" => "迁移账套目录",
        "STORAGE_ATTACH" => "挂载已有账套",
        "SYSTEM_CLEAR_ALL_DATA" => "清空系统全部数据",
        _ => string.IsNullOrWhiteSpace(actionType) ? "系统操作" : actionType
    };

    public static string FormatBackupReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "系统备份";
        string trimmed = reason.Trim();
        return trimmed switch
        {
            "ManualBackup" => "手动创建热备份",
            "DashboardQuickBackup" => "看板快捷热备份",
            "BeforePurchaseImport" => "导入采购开单前自动备份",
            "BeforeMaterialImport" => "导入物料价格前自动备份",
            "BeforeMergeSuppliers" => "合并供应商前自动备份",
            "PreRestoreSafety" => "恢复备份前自动安全快照",
            "PreClearAllDataSafety" => "清空全部数据前自动安全快照",
            _ when trimmed.StartsWith("BeforeRevertMat_", StringComparison.OrdinalIgnoreCase) => "撤销物料批次前自动备份",
            _ when trimmed.StartsWith("BeforeRevert_", StringComparison.OrdinalIgnoreCase) => "撤销采购批次前自动备份",
            _ when trimmed.StartsWith("BeforeReconcileConfirm_", StringComparison.OrdinalIgnoreCase) => "确认核销锁定前自动备份",
            _ when trimmed.StartsWith("BeforeUnconfirm_", StringComparison.OrdinalIgnoreCase) => "反核销解锁前自动备份",
            _ => trimmed
        };
    }
}
