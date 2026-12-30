using ServerlessKakeibo.Api.Application.Transaction.Dto;
using ServerlessKakeibo.Api.Contracts;

namespace ServerlessKakeibo.Api.Application.Transaction.Usecases;

/// <summary>
/// 取引一括作成ユースケース
/// </summary>
public interface ITransactionBatchCreateUseCase
{
    /// <summary>
    /// 取引を一括で作成する。重複候補のある行は登録せずに返す
    /// </summary>
    Task<TransactionBatchCreateResult> ExecuteAsync(
        CreateTransactionBatchRequest request,
        Guid userId,
        CancellationToken cancellationToken = default);
}
