# FinTally 领域不变量与核心口径速查

## 1. 精度与定点换算（`FinanceMath`）

| 维度 | 内存类型 | 舍入策略 | 数据库定点列后缀 | 换算倍率 | 溢出检查 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| 金额（非税/税额/价税合计/容差） | `decimal` | `RoundAmount` (2 位，`AwayFromZero`) | `_scaled4`（向下兼容） | `× 10^4` (`10_000L`) | `checked` |
| 业务度量（重量/单价/数量） | `decimal` | `RoundMetric` (2 位，`AwayFromZero`) | `_scaled6`（向下兼容） | `× 10^6` (`1_000_000L`) | `checked` |
| 税率比例（如 `13%` → `0.13`，`1.5%` → `0.015`） | `decimal` | `RoundTaxRate` (6 位，`AwayFromZero`) | `*_tax_rate_scaled6` | `× 10^6`（专用 `ToScaled6TaxRate`） | `checked` |
| 实算单件含税价 | `decimal` | `RoundMetric` (2 位)，输出 `FormatMetric` | `computed_unit_price_exact` (TEXT) | 2 位文本快照 | - |

- `FinanceMath.TryParseTaxRate` 支持 `"13%"`、`"13％"`、`"0.13"`、`"13"`，统一输出小数形式（如 `0.13m`）。
- `FinanceMath.NormalizeExcelDouble` 使用 `"G15"` 消除 OpenXML IEEE-754 尾数伪影（如 `12.300000000000001 -> 12.3m`）。

## 2. 计价公式（`PricingCalculator`）

### 公斤封顶模式（`PricingMode.WeightCappedKg`）
- 前置校验：`DrawingWeight > 0`，`DeliveryWeight.HasValue && DeliveryWeight >= 0`，`UnitPrice >= 0`，`TaxRate >= 0`。
- `IsOverweightCapped = DeliveryWeight > DrawingWeight`
- `BillableUnitWeight = min(DeliveryWeight, DrawingWeight)`
- `UnitWeightDeviation = DeliveryWeight < DrawingWeight ? RoundMetric(DeliveryWeight - DrawingWeight) : 0m`
- `ComputedUnitPrice = RoundMetric(BillableUnitWeight * UnitPrice)`（2 位四舍五入）

### 按件固定含税单价（`PricingMode.FixedUnitPrice`）
- `ComputedUnitPrice = UnitPrice`
- `BillableUnitWeight = 0m`，`UnitWeightDeviation = null`，`IsOverweightCapped = false`

### 价税反算（双模式通用）
```text
GrossAmount = RoundAmount(ComputedUnitPrice * Quantity)
NetAmount   = (TaxRate == 0) ? GrossAmount : RoundAmount(GrossAmount / (1 + TaxRate))
TaxAmount   = GrossAmount - NetAmount
```

## 3. 文本规范化与唯一键（`TextNormalizer` & `PurchaseRemarkWeightParser`）

- **全半角归一化**：`\u3000 -> ' '`，`\uFF01..\uFF5E -> (ch - 0xFEE0)`，压缩连续空白并 `Trim()`；键段追加 `ToUpperInvariant()`（保留版本字母后缀如 `GMV1401220051` vs `GMV1401220051A`）。
- **物料查找键**（`ResolveMaterialLookupKey`）：规格非空取规范化规格；规格为空回退 `NAME:{规范化货品名称}`。
- **采购唯一业务防重键**（`BuildPurchaseBusinessKey`）：`{DocNo}|{RefDocNo}|{MaterialName}|{Spec}`。
  - 同单据内合法拆仓/分批（同基础键但仓库/数量/送货重签名不同）：`PurchaseImportService` 自动追加 `|SPLIT#{seq}:{WH}` 并发出警告；若签名完全一致则保留原键交由 `DeduplicationAnalyzer` 判 `Invalid` 拦截。
- **内容指纹**（`BuildPurchaseContentFingerprint`）：SHA-256 涵盖 `DocDate|SupplierCanonicalName|WarehouseName|MaterialName|Spec|Unit|QtyScaled6|DeliveryWeightScaled6|RefDocNo|Remark`。
- **备注栏单重解析**（`PurchaseRemarkWeightParser`）：
  - 空备注 → `RemarkPricingKind.Empty` → `FixedUnitPrice`。
  - 匹配 `^(?<weight>\d+(?:\.\d+)?)\s*kg\s*/\s*(?<unit>[^\s/]+)$` 且 `weight > 0` → `WeightPerUnit` → `WeightCappedKg`（单位与明细单位不一致时生成警告）。
  - 其他非空文本或 `weight <= 0` → `UnrecognizedFormat` → 默认 `FixedUnitPrice` 并在导入预检黄色高亮人工复核。

## 4. 关键状态机速查

- **`CalcStatus`**：`Pending` / `Calculated` / `MissingMaterial` / `MissingPrice` / `MissingWeight` / `NoValidPrice` / `ConflictPrice`。
- **`ImportRowBucket`**：`New` / `Duplicate`（键与指纹均一致，跳过） / `Conflict`（键同指纹异，已锁定时禁止覆盖） / `Invalid`（校验失败或文件内重复键，阻断提交）。
- **`ReconcileMatchStatus`**：
  - 通过：`Matched`、`MatchedTolerance`
  - 差异：`QtyDiff`、`WeightDiff`、`DeviationDiff`、`PriceOrAmountDiff`、`SupplierOnly`、`InternalOnly`、`DuplicateInFile`
  - 含税单价差异对比：双方均经 `RoundMetric` 归一化至 2 位小数后直接比对（`RoundMetric(sup) != RoundMetric(int)`）。
- **日期区间冲突检测（`DateRangeOverlapChecker`）**：按 `GroupKey` 过滤 `IsVoided` 后 $O(N\log N)$ 扫描线，检测 `EffectiveFrom > EffectiveTo`、区间重叠（维护最远右端点防漏检短区间）以及断档预警 `DateRangeGapWarning`。
