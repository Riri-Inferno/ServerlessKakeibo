namespace ServerlessKakeibo.Api.Infrastructure.Data.Interfaces;

/// <summary>
/// ユーザー単位の排他ロック
/// </summary>
public interface IUserLock
{
    /// <summary>
    /// ロックを取得する。ほかの処理が保持していれば、解放されるまで待つ
    /// </summary>
    /// <param name="userId">ユーザーID</param>
    /// <param name="timeout">待つ時間の上限</param>
    /// <param name="cancellationToken">キャンセルトークン</param>
    /// <returns>破棄するとロックを解放する</returns>
    /// <exception cref="TimeoutException">時間内に取得できなかった場合</exception>
    Task<IAsyncDisposable> AcquireAsync(
        Guid userId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}
