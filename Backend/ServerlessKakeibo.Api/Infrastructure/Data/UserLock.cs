using Microsoft.EntityFrameworkCore;
using Npgsql;
using ServerlessKakeibo.Api.Infrastructure.Data.Interfaces;

namespace ServerlessKakeibo.Api.Infrastructure.Data;

/// <summary>
/// PostgreSQL のアドバイザリロックによる、ユーザー単位の排他ロック
/// </summary>
/// <remarks>
/// DB で排他するので、Pod が複数あっても効く。
/// ロックはトランザクションに紐づき、プロセスが落ちて接続が切れた場合も DB が解放する。
/// ユーザーの行を FOR UPDATE でロックすると、取引の登録（外部キーの確認）まで待たされるため使わない。
/// </remarks>
public class UserLock : IUserLock
{
    private readonly ApplicationDbContext _context;

    public UserLock(ApplicationDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public async Task<IAsyncDisposable> AcquireAsync(
        Guid userId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // 第3引数の true で、このトランザクションの中だけに効かせる
            var timeoutMs = ((long)timeout.TotalMilliseconds).ToString();
            await _context.Database.ExecuteSqlAsync(
                $"SELECT set_config('lock_timeout', {timeoutMs}, true)", cancellationToken);

            var key = $"user:{userId}";
            await _context.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);

            // このトランザクションはロックを保持するためだけのもので、データは書き込まない。
            // コミットせずに破棄（ロールバック）しても、失われるものはなく、ロックだけが解放される
            return transaction;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            await transaction.DisposeAsync();
            throw new TimeoutException("ユーザーのロックを時間内に取得できませんでした", ex);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }
}
