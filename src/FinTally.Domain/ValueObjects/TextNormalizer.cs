using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FinTally.Domain.ValueObjects;

/// <summary>
/// 业务文本规范化、唯一防重主键构建与内容指纹工具。
/// 统一处理 Excel 中的全半角字符混用（如「胶板（WX)」）、多余空格与大小写。
/// </summary>
public static class TextNormalizer
{
    /// <summary>
    /// 去除首尾空白，将全角空格及全角 ASCII 符号转为半角，并压缩连续内部空白为单个空格。
    /// </summary>
    public static string NormalizeDisplay(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        bool prevWhitespace = false;

        foreach (char ch in input.Trim())
        {
            char mapped = ch switch
            {
                '\u3000' => ' ',
                >= '\uFF01' and <= '\uFF5E' => (char)(ch - 0xFEE0),
                _ => ch
            };

            if (char.IsWhiteSpace(mapped))
            {
                if (!prevWhitespace)
                {
                    sb.Append(' ');
                    prevWhitespace = true;
                }
            }
            else
            {
                sb.Append(mapped);
                prevWhitespace = false;
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// 键字段规范化：先执行半角与空白归一化，再转大写（区分版本后缀如 GMV1401220051 与 GMV1401220051A）。
    /// </summary>
    public static string NormalizeKeySegment(string? input) =>
        NormalizeDisplay(input).ToUpperInvariant();

    /// <summary>
    /// 解析物料唯一查找键：优先采用规范化规格/图号；若规格为空（如附件1「硅胶圈（WX）」），自动回退为 NAME:{货品名称} (P1-7)。
    /// </summary>
    public static string ResolveMaterialLookupKey(string? spec, string materialName)
    {
        string normSpec = NormalizeKeySegment(spec);
        if (!string.IsNullOrEmpty(normSpec))
        {
            return normSpec;
        }

        string normName = NormalizeKeySegment(materialName);
        return string.IsNullOrEmpty(normName) ? string.Empty : $"NAME:{normName}";
    }

    /// <summary>
    /// 规范化供应商名称（用于主名称与简称别名匹配）。
    /// </summary>
    public static string NormalizeSupplierName(string? input) =>
        NormalizeDisplay(input);

    /// <summary>
    /// 构建采购明细唯一业务防重键：单号(PK) | 引用单号(PV) | 货品名称 | 规格。
    /// </summary>
    public static string BuildPurchaseBusinessKey(
        string docNo,
        string? refDocNo,
        string materialName,
        string? spec) =>
        $"{NormalizeKeySegment(docNo)}|{NormalizeKeySegment(refDocNo)}|{NormalizeKeySegment(materialName)}|{NormalizeKeySegment(spec)}";

    /// <summary>
    /// 构建采购明细核心业务字段 SHA-256 指纹，用于精准检测“主键相同但内容被修改”的冲突行。
    /// </summary>
    public static string BuildPurchaseContentFingerprint(
        string docDate,
        string supplierCanonicalName,
        string? warehouseName,
        string materialName,
        string? spec,
        string unit,
        long quantityScaled6,
        long? deliveryWeightScaled6,
        string? refDocNo,
        string? remark)
    {
        string payload = string.Join('|',
            NormalizeKeySegment(docDate),
            NormalizeKeySegment(supplierCanonicalName),
            NormalizeKeySegment(warehouseName),
            NormalizeKeySegment(materialName),
            NormalizeKeySegment(spec),
            NormalizeKeySegment(unit),
            quantityScaled6.ToString(CultureInfo.InvariantCulture),
            deliveryWeightScaled6?.ToString(CultureInfo.InvariantCulture) ?? "NULL",
            NormalizeKeySegment(refDocNo),
            NormalizeDisplay(remark));

        return ComputeSha256Hex(payload);
    }

    public static string ComputeSha256Hex(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeFileSha256Hex(Stream stream)
    {
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }
}
