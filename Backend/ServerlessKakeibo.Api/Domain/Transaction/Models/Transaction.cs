using ServerlessKakeibo.Api.Domain.Receipt.Models;
using ServerlessKakeibo.Api.Domain.ValueObjects;

namespace ServerlessKakeibo.Api.Domain.Transaction.Models;

/// <summary>
/// 取引ドメインモデル
/// </summary>
public class Transaction
{
    public Guid Id { get; set; }
    public TransactionType Type { get; set; } = TransactionType.Expense;
    public DateTimeOffset? TransactionDate { get; set; }
    public decimal? AmountTotal { get; set; }
    public string Currency { get; set; } = "JPY";
    public string? Payer { get; set; }
    public string? Payee { get; set; }
    public PaymentMethod? PaymentMethod { get; set; }
    public TaxInclusionType TaxInclusionType { get; set; } = TaxInclusionType.Unknown;
    public List<TransactionItem> Items { get; set; } = new();
    public List<TaxDetail> Taxes { get; set; } = new();
    public ShopDetails? ShopDetails { get; set; }

    /// <summary>
    /// ドメインルール: 合計金額の計算
    /// </summary>
    /// <remarks>
    /// 支出は項目の合計から計算し、税の扱いに応じて税額を足す。収入は AmountTotal をそのまま使う。
    /// </remarks>
    public decimal CalculateTotal()
    {
        if (Type != TransactionType.Expense)
            return AmountTotal ?? 0;

        var itemsTotal = Items.Sum(i => i.Amount ?? 0);

        // 内税または非課税：項目の合計がそのまま合計
        if (TaxInclusionType is TaxInclusionType.Inclusive or TaxInclusionType.NoTax)
            return itemsTotal;

        // 外税または不明：項目の合計 + 税額
        return itemsTotal + Taxes.Sum(t => t.TaxAmount ?? 0);
    }

    /// <summary>
    /// ドメインルール: 支出の合計金額が、計算した合計と一致すること（1円未満の差は端数として許容）
    /// </summary>
    /// <remarks>
    /// 収入の項目は任意なので、常に一致とみなす。
    /// </remarks>
    public bool IsTotalConsistent()
        => Type != TransactionType.Expense
            || Math.Abs(CalculateTotal() - (AmountTotal ?? 0)) < 1.0m;

    /// <summary>
    /// ドメインルール: 取引の整合性チェック
    /// </summary>
    public bool IsValid()
    {
        // 金額が0以下は不正
        if (AmountTotal == null || AmountTotal <= 0)
            return false;

        // 項目がない支出は、ここでは不正としない（TransactionDomainService が別のエラーとして扱う）
        return !Items.Any() || IsTotalConsistent();
    }

    /// <summary>
    /// ドメインルール: 税額の整合性チェック
    /// </summary>
    public bool AreTaxesValid()
    {
        if (!Taxes.Any())
            return true;

        var itemsTotal = Items.Sum(i => i.Amount ?? 0);
        if (itemsTotal <= 0)
            return true;

        // 税率が設定されている税情報のみ検証
        foreach (var tax in Taxes)
        {
            // 税率がnullの場合は固定額として扱うのでスキップ
            if (!tax.TaxRate.HasValue)
                continue;

            // 税額がnullの場合はスキップ
            if (!tax.TaxAmount.HasValue)
                continue;

            var taxRate = tax.TaxRate.Value;
            var taxAmount = tax.TaxAmount.Value;

            // 課税対象額が指定されている場合はそれを使用、なければ項目合計を使用
            var taxableAmount = tax.TaxableAmount ?? itemsTotal;

            // 期待される税額を計算
            var expectedTax = taxableAmount * (taxRate / 100m);

            // 税額が期待値から大きく外れていないかチェック
            var diff = Math.Abs(taxAmount - expectedTax);
            var tolerance = Math.Max(expectedTax * 0.15m, 2.0m); // 15%または2円の誤差許容

            if (diff > tolerance)
                return false;
        }

        return true;
    }
}
