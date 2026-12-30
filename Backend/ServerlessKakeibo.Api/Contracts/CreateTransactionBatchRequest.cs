namespace ServerlessKakeibo.Api.Contracts;

/// <summary>
/// 取引一括作成リクエスト
/// </summary>
public class CreateTransactionBatchRequest
{
    /// <summary>
    /// 1回に渡せる行数の上限
    /// </summary>
    public const int MaxRows = 100;

    /// <summary>
    /// 登録する取引一覧
    /// </summary>
    public List<CreateTransactionBatchRow?> Transactions { get; set; } = new();
}

/// <summary>
/// 一括作成の1行（単発の作成リクエスト + 重複の扱い）
/// </summary>
public class CreateTransactionBatchRow : CreateTransactionRequest
{
    /// <summary>
    /// true なら重複検知をせずに登録する（重複候補を確認し、別の取引と判断した行に付ける）
    /// </summary>
    public bool AllowDuplicate { get; set; }
}
