---
name: fintally-financial-domain
description: >-
  Use this skill when modifying or extending FinTally's core financial pricing,
  tax breakdown, price-rule matching, date-range overlap detection, deduplication
  bucketing, remark weight parsing, or supplier reconciliation logic in
  FinTally.Domain or FinTally.Application (AccountingService, ReconciliationService,
  PurchaseImportService, MaterialImportService).
---

# FinTally 核心财务领域引擎开发规范

用于指导 `FinTally.Domain` 纯领域引擎与 `FinTally.Application` 核心核算/对账编排的开发，守护财务级零浮点精度与核心业务守恒律。详细公式、状态枚举与业务键规范见 [domain-invariants.md](./references/domain-invariants.md)。

## 架构边界（强制）

- `FinTally.Domain`（`net10.0`）**零外部 NuGet 依赖**：禁止引入 Dapper、SQLite、ClosedXML、WPF 或任何 I/O 代码；所有引擎保持无状态纯函数（输入只读 DTO/record，输出确定性结果）。
- 所有跨行/跨库编排（如预加载价格索引防 N+1、事务边界、日志与备份）放在 `FinTally.Application/Services/`，领域引擎只负责可单测的核心算法。

## 核心财务不变量（修改前必检）

1. **零二进制浮点算术**：
   - 金额、重量、单价、数量、税率全链路仅允许使用 `decimal`；禁止 `double`/`float` 参与计算或隐式转换。
   - 金额舍入统一调用 `FinanceMath.RoundAmount`（2 位小数，`MidpointRounding.AwayFromZero`）；业务度量指标（数量、重量、单价、含税单价）调用 `FinanceMath.RoundMetric`（2 位小数，`AwayFromZero`）；税率比例专用 `FinanceMath.RoundTaxRate`（6 位小数，`AwayFromZero`，保护 `1.5%` = `0.015` 等小数税率）。
2. **公斤封顶与 2 位精度核算**：
   - `PricingMode.WeightCappedKg`：先对输入重量/单价/数量按 `RoundMetric` 归整至 2 位，`BillableUnitWeight = min(DeliveryWeight, DrawingWeight)`；`UnitWeightDeviation` 仅保留负值与 `0`（送货重 `>=` 图重时恒为 `0`，**绝不记录总偏差**）。
   - `ComputedUnitPrice = RoundMetric(BillableUnitWeight * UnitPrice)` 按 2 位四舍五入后参与 `Quantity` 乘法，并通过 `FinanceMath.FormatMetric` 固化快照至 `ComputedUnitPriceExact`。
   - `PricingMode.FixedUnitPrice`：`BillableUnitWeight = 0m`，`UnitWeightDeviation = null`。
3. **价税反算严格守恒**：
   - 顺序固定：`GrossAmount = RoundAmount(ComputedUnitPrice * Quantity)` → `NetAmount = taxRate == 0 ? GrossAmount : RoundAmount(GrossAmount / (1 + taxRate))` → `TaxAmount = GrossAmount - NetAmount`。
   - 必须恒满足 `NetAmount + TaxAmount == GrossAmount`；禁止分别独立舍入 `NetAmount` 与 `TaxAmount`。
4. **价格区间匹配与计价模式优先级**：
   - 时间窗口优先通过 `RefDocMonthExtractor.TryExtract(refDocNo)` 提取 `YYYY-MM`（整月 `[1日..月末]`），提取失败再回退 `DocDate`（单日）。
   - 若明细行已有 `ItemPricingMode`（如由 `PurchaseRemarkWeightParser` 解析备注 `1.2Kg/件` 或人工预检覆盖），优先采用 `itemPricingMode ?? matched.PricingMode`。
   - 跳过 `IsVoided == true` 规则；同周期命中多条规则必须返回 `CalcStatus.ConflictPrice` 交由人工裁决，禁止静默择一。
5. **已锁定记录不可变**：
   - `is_locked == true` 的采购明细在自动核算（`AccountingService`）、冲突覆盖（`PurchaseImportService`）、补重与人工裁决中必须跳过或阻断，避免篡改已核销账目。
6. **对账三项金额独立校验**：
   - `ReconciliationEngine.CompareMatchedPair` 必须独立比对 `GrossAmount`、`NetAmount`、`TaxAmount`；**绝不可**因价税合计在容差内而跳过非税金额/税额校验（防止税率错配漏检）。
   - 精确键 `DocNo + RefDocNo + MaterialName + Spec` 优先 HashJoin；仅当供应商行缺少单号或引用单号时进入降级匹配队列，且必须标记 `[降级匹配需复核]`。

## 标准开发流程

1. **确认不变量影响面**：先查阅 [domain-invariants.md](./references/domain-invariants.md)，明确本次改动涉及的值对象、枚举、业务键或计算口径。
2. **先改领域引擎，再补编排服务**：
   - 文本/键归一化复用 `TextNormalizer`（全半角、空格压缩、规格为空回退 `NAME:{货品名称}`）。
   - 新增或修改枚举时，务必同步检查 `SqliteEnumMapper` 与数据库 `CHECK` 约束（需激活 `fintally-sqlite-persistence` skill）。
3. **补充边界单元测试**：
   - 在 `tests/FinTally.Domain.Tests/`（`PricingCalculatorTests.cs`、`MatchingDedupReconcileTests.cs`）覆盖：超重封顶、偏轻负偏差、等重零偏差、按件固定模式、跨月/部分月覆盖、月中调价冲突、四舍五入中点（`.005`）、税率错配容差场景。
4. **端到端验证**：
   - 运行领域单测：`dotnet test tests/FinTally.Domain.Tests/FinTally.Domain.Tests.csproj --configuration Release`
   - 若改动涉及 `Application` 服务，运行全量测试：`dotnet test FinTally.sln --configuration Release`
