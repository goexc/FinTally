---
name: fintally-excel-codecs
description: >-
  Use this skill when modifying or adding Excel parsers, exporters, or template
  generators in FinTally.Infrastructure/Excel (ThirdPartyVoucherBlockParser,
  MaterialMasterParser, FormatABlockCodec, AccountingFlatExcelExporter,
  ReconciliationReportExporter, ExcelTemplateGenerator, AuxiliaryExcelService,
  ExcelCellHelper).
---

# FinTally 多格式财务 Excel 编解码开发规范

用于维护 FinTally 三大核心 Excel 编解码器（第三方采购开单、财务物料价格表、标准采购开单）、差异/平铺报表导出及模板生成。各模板的精确列顺序与格式契约见 [excel-contracts.md](./references/excel-contracts.md)。

## 1. 通用读取与数值保真铁律（`ExcelCellHelper`）

- **共享只读 + 流式哈希**：打开待导入 `.xlsx` 必须使用 `ExcelCellHelper.OpenWorkbookReadOnly`（`FileShare.ReadWrite`，流式计算 SHA-256 后复位流构造 `XLWorkbook` 并即刻释放 `FileStream`），杜绝占用用户正在 Excel 中打开的文件，并避免 `File.ReadAllBytes` 二次内存拷贝。
- **消除 IEEE-754 尾数伪影**：ClosedXML/MiniExcel 读出的 `double` 数值必须经 `FinanceMath.NormalizeExcelDouble(raw)`（`"G15"`）再转 `decimal`，绝不直接 `(decimal)cell.GetDouble()`。
- **表头键值相邻格防越界**：读取横排元信息（如「日期」「单号」「发票号」「供应商」）统一调用 `ExcelCellHelper.FindAdjacentCell`，其遇到右侧 `KnownHeaderLabels` 会立即返回 `null`，防止空白字段越界误吞相邻标签（P1-5）。
- **统一日期标准（`YYYY-MM-DD`）**：所有导入模板与导出报表中的日期单元格统一调用 `ExcelCellHelper.SetDateCell` 写入 Excel 原生日期类型并设置单元格格式 `yyyy-mm-dd`（如 `2026-01-01`，MiniExcel 流式通道通过 `OpenXmlConfiguration` + `DynamicExcelColumn` 同步保持一致）；导入解析（ClosedXML 与 MiniExcel 双通道）共用 `ExcelCellHelper.TryReadDateOnly` / `TryParseDateObject` / `ReadNormalizedDateOrText`，兼容历史斜杠、简写、点分、中文日期、紧凑 8 位数字及 Excel 序列号并统一归一化为 `YYYY-MM-DD`。
- **异步与取消**：所有解析/导出耗时逻辑包裹在 `Task.Run(..., ct)` 或流式异步中，循环内定期调用 `ct.ThrowIfCancellationRequested()`；输出文件前先 `Directory.CreateDirectory` 确保父目录存在。

## 2. 分级流式通道（ClosedXML vs MiniExcel）

FinTally 同时引入 `ClosedXML` 与 `MiniExcel`，按数据规模分级切换，严禁把两套解析口径改分叉：

| 场景 | 阈值 | 小文件通道（样式优先） | 大文件通道（恒定低内存） |
| :--- | :--- | :--- | :--- |
| 物料价格表读取（`MaterialMasterParser`） | `>= 512 KB` | ClosedXML `ParseInternal` | MiniExcel `ParseStreamingMiniExcel` (`fs.Query(useHeaderRow: false)`) |
| 核算平铺表导出（`AccountingFlatExcelExporter`） | `> 10,000 行` | ClosedXML `ExportStyledClosedXml` | MiniExcel `ExportStreamingMiniExcelAsync` (`yield return`) |

> **关键红线**：修改 `MaterialMasterParser` 或 `AccountingFlatExcelExporter` 的列识别、校验规则、默认计价推断或表头名称时，**必须同步修改 ClosedXML 与 MiniExcel 两条路径**，并用覆盖 `>= 512 KB` 或显式调用 `internal` 方法的集成测试交叉验证两通道输出完全一致！

## 3. 三类真实业务格式容错红线

1. **第三方采购开单（`ThirdPartyVoucherBlockParser`）**：
   - 四态状态机 `SeekingVoucher -> ParsingHeader -> ParsingItems -> ParsingFooter`，必须兼容单 Sheet 纵向多单据、跨多 Sheet、无「采购开单」标题直接以「单号+日期」开启新单据、以及无合计行直接衔接下一单据。
   - 同时保留合计行数量自检与备注栏单重解析（复用 `PurchaseRemarkWeightParser`），禁止假设存在固定列索引。
2. **财务物料价格表（`MaterialMasterParser`）**：
   - 双同名「备注」列**必须按列位置顺序区分**（前者为 `PriceRemark`，后者为 `ConfirmRemark`）。
   - 表头归一化压缩多余空格（适配「供应商  是否同意」）。
   - 混合日期格式兼容 Excel `DateTime`、OADate 序列号及常见文本日期（`M/d/yyyy`、`yyyy/MM/dd`、`yyyy-MM-dd` 等）。
   - 规格含「作废」标记 `IsVoided = true`；含 `/中文说明` 产生 `AdvisoryWarning` 供导入预检决定是否剥离；缺少「税率」列必须阻断提示；规格为空自动通过 `TextNormalizer.ResolveMaterialLookupKey` 回退 `NAME:{品名}`。
3. **标准采购开单（原格式 A）双向对称（`FormatABlockCodec`）**：
   - 导出与回读必须严格对称：15 列固定表头（按「含税单价 / 金额 / 税率 / 税额 / 价税合计」排列，缺少必填「税率」列必须阻断提示）、单据头「价税合计」与明细金额统一 2 位小数（`#,##0.00`）、数量/重量/单价统一 2 位小数（`0.##`）、多单号在同 Sheet 纵向拼接（空 2 行分隔）。
   - 改动 `FormatABlockCodec.ExportAsync` 时，务必验证 `FormatABlockCodec.ParseAsync` 能无损回读，确保供应商对账闭环不被破坏。

## 4. 验证步骤

1. 在 `tests/FinTally.Integration.Tests/Phase2ExcelAndWorkflowIntegrationTests.cs`、`Phase4ReconciliationIntegrationTests.cs` 或 `AuditRemediationIntegrationTests.cs` 中使用内存生成的 `.xlsx` 覆盖新增脏数据场景、双向回读与大小文件双通道等价性。
2. 运行测试：
   `dotnet test tests/FinTally.Integration.Tests/FinTally.Integration.Tests.csproj --configuration Release`
