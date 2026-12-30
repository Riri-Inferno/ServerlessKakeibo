using ServerlessKakeibo.Api.Application.Transaction.Mappers;
using ServerlessKakeibo.Api.Common.Helpers;
using ServerlessKakeibo.Api.Contracts;
using ServerlessKakeibo.Api.Domain.ValueObjects;
using Shouldly;

namespace ServerlessKakeibo.Api.Tests.Transactions;

/// <summary>
/// 重複検知のキー（日本時間の日 + 保存される金額）の計算
/// </summary>
public class DuplicateKeyTests
{
    [Theory]
    [InlineData("2026-12-05T00:00:00+09:00", "2026-12-04T15:00:00Z")]
    [InlineData("2026-12-05T08:59:59+09:00", "2026-12-04T15:00:00Z")] // UTC では前日
    [InlineData("2026-12-05T23:59:59+09:00", "2026-12-04T15:00:00Z")]
    [InlineData("2026-12-06T00:00:00+09:00", "2026-12-05T15:00:00Z")]
    [InlineData("2026-12-05T00:00:00Z", "2026-12-04T15:00:00Z")] // 画面から登録した取引（UTC の 0 時）
    [InlineData("2026-12-31T20:00:00-05:00", "2026-12-31T15:00:00Z")] // 日本時間では翌年
    public void 日の範囲は日本時間で区切る(string value, string expectedStart)
    {
        var (start, end) = JstHelper.GetDayRangeUtc(DateTimeOffset.Parse(value));

        start.ShouldBe(DateTimeOffset.Parse(expectedStart));
        end.ShouldBe(start.AddDays(1));
        // Npgsql は、オフセットが 0 でない値を timestamptz の引数に受け付けない
        start.Offset.ShouldBe(TimeSpan.Zero);
        end.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(TaxInclusionType.Inclusive, 90)]
    [InlineData(TaxInclusionType.NoTax, 90)]
    [InlineData(TaxInclusionType.Exclusive, 98)]
    [InlineData(TaxInclusionType.Unknown, 98)]
    [InlineData(null, 98)]
    public void 支出の合計は品目から計算し_外税か不明なら税額を足す(TaxInclusionType? inclusion, int expected)
    {
        var request = new CreateTransactionRequest
        {
            Type = TransactionType.Expense,
            AmountTotal = 9999,
            TaxInclusionType = inclusion,
            Items =
            [
                new() { Name = "商品", Amount = 100 },
                new() { Name = "値引き", ItemType = TransactionItemType.Discount, Amount = -10 },
            ],
            Taxes = [new() { TaxAmount = 8 }, new() { TaxAmount = null }],
        };

        TransactionCreateMapper.ToDomainModel(request).CalculateTotal().ShouldBe(expected);
    }

    [Fact]
    public void 収入の合計はリクエストの値をそのまま使う()
    {
        var request = new CreateTransactionRequest
        {
            Type = TransactionType.Income,
            AmountTotal = 250_000,
            Items = [new() { Name = "基本給", Amount = 300_000 }],
            Taxes = [new() { TaxAmount = 50_000 }],
        };

        TransactionCreateMapper.ToDomainModel(request).CalculateTotal().ShouldBe(250_000);
    }
}
