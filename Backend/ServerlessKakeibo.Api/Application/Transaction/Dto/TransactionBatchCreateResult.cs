using System.Text.Json.Serialization;
using ServerlessKakeibo.Api.Common.Helpers;
using ServerlessKakeibo.Api.Domain.ValueObjects;

namespace ServerlessKakeibo.Api.Application.Transaction.Dto;

/// <summary>
/// 取引一括作成の結果。リクエストの各行は、いずれか1つのリストに入る
/// </summary>
public class TransactionBatchCreateResult
{
    /// <summary>
    /// 登録した行
    /// </summary>
    public List<BatchCreatedRow> Created { get; set; } = new();

    /// <summary>
    /// 重複候補があったため、登録しなかった行
    /// </summary>
    public List<BatchDuplicateRow> Duplicates { get; set; } = new();

    /// <summary>
    /// エラーのため、登録しなかった行
    /// </summary>
    public List<BatchErrorRow> Errors { get; set; } = new();
}

/// <param name="Index">リクエスト内の行番号（0始まり）</param>
/// <param name="Id">登録した取引のID</param>
public record BatchCreatedRow(int Index, Guid Id);

/// <param name="Index">リクエスト内の行番号（0始まり）</param>
/// <param name="Reason">existing（登録済みの取引と重複）または in_batch（同じバッチの前の行と重複）</param>
/// <param name="Candidates">重複候補の取引</param>
public record BatchDuplicateRow(int Index, string Reason, List<DuplicateCandidate> Candidates)
{
    public const string ReasonExisting = "existing";
    public const string ReasonInBatch = "in_batch";
}

/// <param name="Index">リクエスト内の行番号（0始まり）</param>
/// <param name="Message">エラー内容</param>
public record BatchErrorRow(int Index, string Message);

/// <summary>
/// 重複候補の取引（同じ取引かどうかを見比べるための情報）
/// </summary>
public class DuplicateCandidate
{
    public Guid Id { get; set; }

    public TransactionType Type { get; set; }

    /// <summary>
    /// 取引日時（重複を判定した「日」と揃うように、日本時間で返す）
    /// </summary>
    [JsonConverter(typeof(DateTimeOffsetJstJsonConverter))]
    public DateTimeOffset TransactionDate { get; set; }

    public decimal AmountTotal { get; set; }

    public string? Payer { get; set; }

    public string? Payee { get; set; }

    public string? PaymentMethod { get; set; }

    public List<string> ItemNames { get; set; } = new();
}
