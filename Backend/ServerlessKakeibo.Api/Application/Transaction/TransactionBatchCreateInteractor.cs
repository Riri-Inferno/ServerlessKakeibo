using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ServerlessKakeibo.Api.Application.Transaction.Dto;
using ServerlessKakeibo.Api.Application.Transaction.Mappers;
using ServerlessKakeibo.Api.Application.Transaction.Usecases;
using ServerlessKakeibo.Api.Common.Exceptions;
using ServerlessKakeibo.Api.Common.Helpers;
using ServerlessKakeibo.Api.Contracts;
using ServerlessKakeibo.Api.Infrastructure.Data.Entities;
using ServerlessKakeibo.Api.Infrastructure.Data.Interfaces;
using ServerlessKakeibo.Api.Infrastructure.Repository.Interfaces;

namespace ServerlessKakeibo.Api.Application.Transaction;

/// <summary>
/// 取引一括作成インタラクター
/// </summary>
/// <remarks>
/// 行ごとに独立して、上から順に「重複の確認 → 登録」を行う。全件成功か全件取り消しかにはしない。
/// 先に登録した行も次の行の確認で見つかるので、バッチ内の重複も同じ検索で検知できる。
/// 同じユーザーのバッチは1つずつ処理する。同時に届いたバッチが、互いの登録前に重複を確認して
/// 二重に登録するのを防ぐため。
/// </remarks>
public class TransactionBatchCreateInteractor : ITransactionBatchCreateUseCase
{
    // 100件でも通常は1秒かからない。これ以上待つなら、先の処理が詰まっているとみなす
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    private readonly IUserLock _userLock;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TransactionBatchCreateInteractor> _logger;

    public TransactionBatchCreateInteractor(
        IUserLock userLock,
        IServiceScopeFactory scopeFactory,
        ILogger<TransactionBatchCreateInteractor> logger)
    {
        _userLock = userLock ?? throw new ArgumentNullException(nameof(userLock));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// 取引を一括で作成
    /// </summary>
    public async Task<TransactionBatchCreateResult> ExecuteAsync(
        CreateTransactionBatchRequest request,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (userId == Guid.Empty)
            throw new ArgumentException("User ID cannot be empty", nameof(userId));

        if (request.Transactions == null || request.Transactions.Count == 0)
            throw new ArgumentException("取引を1件以上指定してください");

        if (request.Transactions.Count > CreateTransactionBatchRequest.MaxRows)
            throw new ArgumentException(
                $"一度に登録できるのは{CreateTransactionBatchRequest.MaxRows}件までです");

        // ロックは専用の接続とトランザクションで保持する。各行の登録は別の DbContext で行ごとにコミットするので、
        // ロックの解放（ロールバック）で取り消されることはない
        await using var userLock = await _userLock.AcquireAsync(userId, LockTimeout, cancellationToken);

        var result = new TransactionBatchCreateResult();
        var createdIds = new HashSet<Guid>();

        for (var index = 0; index < request.Transactions.Count; index++)
        {
            var row = request.Transactions[index];

            var validationErrors = Validate(row);
            if (validationErrors.Count > 0)
            {
                result.Errors.Add(new BatchErrorRow(index, string.Join(", ", validationErrors)));
                continue;
            }

            try
            {
                // 保存時に合計は計算した値で上書きされる。金額の読み取りミスや税の扱いの誤りを
                // 黙って登録しないように、送られた合計と食い違う行はエラーにする
                var transaction = TransactionCreateMapper.ToDomainModel(row!);
                if (!transaction.IsTotalConsistent())
                {
                    result.Errors.Add(new BatchErrorRow(index,
                        $"amountTotal（{transaction.AmountTotal:0.##}）が、品目と税から計算した合計（{transaction.CalculateTotal():0.##}）と一致しません。" +
                        "品目の金額と税の扱い（taxInclusionType）を確認してください"));
                    continue;
                }

                // 失敗した行のエンティティが DbContext に残ると、次の行の保存でまた失敗する。
                // 行ごとにスコープを分けて、DbContext を使い回さない
                await using var scope = _scopeFactory.CreateAsyncScope();

                if (!row!.AllowDuplicate)
                {
                    var candidates = await FindDuplicatesAsync(
                        scope.ServiceProvider, row, userId, cancellationToken);

                    if (candidates.Count > 0)
                    {
                        var reason = candidates.All(c => createdIds.Contains(c.Id))
                            ? BatchDuplicateRow.ReasonInBatch
                            : BatchDuplicateRow.ReasonExisting;
                        result.Duplicates.Add(new BatchDuplicateRow(
                            index, reason, candidates.Select(ToCandidate).ToList()));
                        continue;
                    }
                }

                var created = await scope.ServiceProvider
                    .GetRequiredService<ITransactionCreateUseCase>()
                    .ExecuteAsync(row, userId, cancellationToken);

                createdIds.Add(created.TransactionId);
                result.Created.Add(new BatchCreatedRow(index, created.TransactionId));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // ここで例外を投げると、登録済みの行を呼び出し元に伝えられない。行のエラーとして返す
                _logger.LogError(ex, "一括作成の行の登録に失敗しました。Index: {Index}, UserId: {UserId}", index, userId);
                result.Errors.Add(new BatchErrorRow(index, ToErrorMessage(ex)));
            }
        }

        _logger.LogInformation(
            "取引を一括作成しました。UserId: {UserId}, 登録: {Created}, 重複候補: {Duplicates}, エラー: {Errors}",
            userId, result.Created.Count, result.Duplicates.Count, result.Errors.Count);

        return result;
    }

    /// <summary>
    /// 同じ日（日本時間）・同じ金額の取引を探す
    /// </summary>
    /// <remarks>
    /// 店名はレシートと決済アプリで表記が違うことがあるため、条件に入れない。
    /// 金額は、実際に保存される合計（品目と税から計算した値）で比べる。
    /// </remarks>
    private static Task<List<TransactionEntity>> FindDuplicatesAsync(
        IServiceProvider services,
        CreateTransactionRequest row,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var (start, end) = JstHelper.GetDayRangeUtc(row.TransactionDate);
        // 保存先の列（decimal(18,2)）の丸めに合わせる
        var amount = Math.Round(
            TransactionCreateMapper.ToDomainModel(row).CalculateTotal(), 2, MidpointRounding.AwayFromZero);

        return services.GetRequiredService<ITransactionRepository>()
            .GetByDateRangeAndAmountAsync(userId, start, end, amount, cancellationToken);
    }

    /// <summary>
    /// 1行分の入力を検証
    /// </summary>
    /// <remarks>
    /// Validator は子のオブジェクトを検証しないので、品目などは個別に検証する。
    /// </remarks>
    private static List<string> Validate(CreateTransactionBatchRow? row)
    {
        if (row == null)
            return new List<string> { "取引が空です" };

        var errors = new List<string>();

        // DateTimeOffset は null にならず、Required では未指定を検出できない
        if (row.TransactionDate == default)
            errors.Add("取引日時は必須です");

        ValidateObject(row, "", errors);
        ValidateList(row.Items, "items", errors);
        ValidateList(row.Taxes, "taxes", errors);
        if (row.ShopDetails != null)
            ValidateObject(row.ShopDetails, "shopDetails: ", errors);

        return errors;
    }

    private static void ValidateList<T>(List<T>? list, string name, List<string> errors)
        where T : class
    {
        if (list == null)
        {
            errors.Add($"{name}にnullは指定できません");
            return;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is { } element)
                ValidateObject(element, $"{name}[{i}]: ", errors);
            else
                errors.Add($"{name}[{i}]: 値が空です");
        }
    }

    private static void ValidateObject(object target, string prefix, List<string> errors)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(target, new ValidationContext(target), results, validateAllProperties: true);
        errors.AddRange(results.Select(r => prefix + r.ErrorMessage));
    }

    private static string ToErrorMessage(Exception ex) => ex switch
    {
        BusinessRuleException => ex.Message,
        DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } }
            => "保存に失敗しました。カテゴリIDが正しいか確認してください",
        // 上のどれでもない例外は、内部の情報を含むことがあるので中身を返さない（ログには残る）
        _ => "登録中にエラーが発生しました"
    };

    private static DuplicateCandidate ToCandidate(TransactionEntity entity) => new()
    {
        Id = entity.Id,
        Type = entity.Type,
        TransactionDate = entity.TransactionDate!.Value,
        AmountTotal = entity.AmountTotal!.Value,
        Payer = entity.Payer,
        Payee = entity.Payee,
        PaymentMethod = entity.PaymentMethod,
        ItemNames = entity.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.Name))
            .Select(i => i.Name!)
            .ToList()
    };
}
