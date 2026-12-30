using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ServerlessKakeibo.Api.Infrastructure.Data.Entities;
using Shouldly;

namespace ServerlessKakeibo.Api.Tests.Transactions;

/// <summary>
/// POST /Transaction/batch
/// </summary>
public class TransactionBatchTests(ApiFixture api) : IClassFixture<ApiFixture>, IAsyncLifetime
{
    private const string Noon = "2026-12-05T12:00:00+09:00";

    private HttpClient _client = default!;
    private Guid _userId;

    public async ValueTask InitializeAsync() => (_client, _userId) = await api.CreateUserClientAsync();

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    #region 登録

    [Fact]
    public async Task 重複のない行はすべて登録する()
    {
        var result = await PostBatchAsync(
            Row(Noon, 580),
            Row(Noon, 581), // 同じ日でも金額が違う
            Row("2026-12-06T12:00:00+09:00", 580)); // 同じ金額でも日が違う

        result.CreatedIndexes.ShouldBe([0, 1, 2]);
        result.Duplicates.ShouldBeEmpty();
        result.Errors.ShouldBeEmpty();

        var saved = await GetSavedAsync();
        saved.Select(t => t.Id).ShouldBe(result.Created.Select(c => c.Id), ignoreOrder: true);
        saved.ShouldAllBe(t => t.Items.Count == 1);
    }

    [Fact]
    public async Task 登録_重複候補_エラーが混ざっても_元の行番号で返す()
    {
        await PostBatchAsync(Row(Noon, 100));

        var result = await PostBatchAsync(
            Row(Noon, 200),
            Row(Noon, 100),
            Row(Noon, 300, r => r["items"] = new JsonArray()),
            Row(Noon, 400));

        result.CreatedIndexes.ShouldBe([0, 3]);
        result.Duplicates.ShouldHaveSingleItem().Index.ShouldBe(1);
        result.Errors.ShouldHaveSingleItem().Index.ShouldBe(2);
        (await GetSavedAsync()).Select(t => t.AmountTotal).ShouldBe([100m, 200m, 400m], ignoreOrder: true);
    }

    #endregion

    #region 登録済みの取引との重複

    [Fact]
    public async Task 同じ日で同じ金額の取引があれば_店名が違っても登録せず_見比べる情報を返す()
    {
        var existing = await PostBatchAsync(Row("2026-12-05T12:10:00+09:00", 580, r =>
        {
            r["payer"] = "自分";
            r["payee"] = "セブン-イレブン";
            r["paymentMethod"] = "PayPay";
            r["items"] = new JsonArray(Item("おにぎり", 200), Item("お茶", 380));
        }));

        var result = await PostBatchAsync(Row("2026-12-05T18:00:00+09:00", 580, r => r["payee"] = "SEVEN ELEVEN"));

        result.Created.ShouldBeEmpty();
        var duplicate = result.Duplicates.ShouldHaveSingleItem();
        duplicate.Reason.ShouldBe("existing");

        var candidate = duplicate.Candidates.ShouldHaveSingleItem();
        candidate.Id.ShouldBe(existing.Created.Single().Id);
        candidate.Type.ShouldBe("Expense");
        candidate.TransactionDate.ShouldBe("2026-12-05T12:10:00+09:00"); // 文字列のまま比べて、日本時間の表記を確かめる
        candidate.AmountTotal.ShouldBe(580);
        candidate.Payer.ShouldBe("自分");
        candidate.Payee.ShouldBe("セブン-イレブン");
        candidate.PaymentMethod.ShouldBe("PayPay");
        candidate.ItemNames.ShouldBe(["おにぎり", "お茶"], ignoreOrder: true);

        (await GetSavedAsync()).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("2026-12-05T00:00:00+09:00", "2026-12-05T23:59:59+09:00", true)] // 日の両端
    [InlineData("2026-12-05T08:00:00+09:00", "2026-12-05T10:00:00+09:00", true)] // UTC では日をまたぐ
    [InlineData("2026-12-05", "2026-12-05T00:30:00+09:00", true)] // 画面からの登録は日付だけ
    [InlineData("2026-12-05T23:59:59+09:00", "2026-12-06T00:00:00+09:00", false)] // 1 秒違いで翌日
    [InlineData("2026-12-06T00:00:00+09:00", "2026-12-05T12:00:00+09:00", false)] // 翌日の 0 時ちょうどは含めない
    [InlineData("2026-12-05T10:00:00+09:00", "2026-12-06T08:00:00+09:00", false)] // UTC では同じ日
    public async Task 同じ日かどうかは日本時間で判定する(string existing, string incoming, bool isDuplicate)
    {
        await PostBatchAsync(Row(existing, 580));

        var result = await PostBatchAsync(Row(incoming, 580));

        result.Duplicates.Count.ShouldBe(isDuplicate ? 1 : 0);
        result.Created.Count.ShouldBe(isDuplicate ? 0 : 1);
    }

    [Fact]
    public async Task 金額は_送られた合計ではなく保存される合計で比べる()
    {
        await PostBatchAsync(Row(Noon, 107.6m));

        // 合計は 108 と書かれているが、外税の端数を含む 107.6 で保存される
        var result = await PostBatchAsync(Row(Noon, 108, r => SetExclusiveTax(r, 100, 7.6m)));

        result.Duplicates.ShouldHaveSingleItem().Candidates.ShouldHaveSingleItem().AmountTotal.ShouldBe(107.6m);
    }

    [Fact]
    public async Task 小数第3位以下がある金額も_保存時の丸めに合わせて比べる()
    {
        // decimal(18,2) の列では 10.13 になる。丸め方が違うと 10.12 になり、再送で二重に登録される
        await PostBatchAsync(Row(Noon, 10.125m));

        var result = await PostBatchAsync(Row(Noon, 10.125m));

        result.Duplicates.ShouldHaveSingleItem().Candidates.ShouldHaveSingleItem().AmountTotal.ShouldBe(10.13m);
    }

    [Fact]
    public async Task 候補が複数あれば_すべて返す()
    {
        await PostBatchAsync(Row(Noon, 580), Row(Noon, 580, AllowDuplicate));

        var result = await PostBatchAsync(Row(Noon, 580));

        result.Duplicates.ShouldHaveSingleItem().Candidates.Count.ShouldBe(2);
    }

    [Fact]
    public async Task 削除した取引は候補にしない()
    {
        var first = await PostBatchAsync(Row(Noon, 580));
        (await _client.DeleteAsync($"/Transaction/{first.Created.Single().Id}", Ct)).EnsureSuccessStatusCode();

        var result = await PostBatchAsync(Row(Noon, 580));

        result.Created.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ほかのユーザーの取引は候補にしない()
    {
        var (other, _) = await api.CreateUserClientAsync();
        using (other)
            await PostBatchAsync(other, Row(Noon, 580));

        var result = await PostBatchAsync(Row(Noon, 580));

        result.Created.Count.ShouldBe(1);
        result.Duplicates.ShouldBeEmpty();
    }

    #endregion

    #region 同じバッチ内の重複

    [Fact]
    public async Task バッチ内の重複は_最初の行だけ登録し_残りをin_batchで返す()
    {
        var result = await PostBatchAsync(Row(Noon, 580), Row(Noon, 580), Row(Noon, 580));

        var createdId = result.Created.ShouldHaveSingleItem().Id;
        result.CreatedIndexes.ShouldBe([0]);
        result.Duplicates.Select(d => d.Index).ShouldBe([1, 2]);
        result.Duplicates.ShouldAllBe(d => d.Reason == "in_batch");
        result.Duplicates.ShouldAllBe(d => d.Candidates.Single().Id == createdId);
        (await GetSavedAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task 登録済みとバッチ内の両方に候補があれば_existingで返す()
    {
        await PostBatchAsync(Row(Noon, 580));

        var result = await PostBatchAsync(Row(Noon, 580, AllowDuplicate), Row(Noon, 580));

        result.CreatedIndexes.ShouldBe([0]);
        var duplicate = result.Duplicates.ShouldHaveSingleItem();
        duplicate.Index.ShouldBe(1);
        duplicate.Reason.ShouldBe("existing");
        duplicate.Candidates.Count.ShouldBe(2);
    }

    [Fact]
    public async Task エラーで登録されなかった行は_後の行の重複候補にならない()
    {
        var result = await PostBatchAsync(
            Row(Noon, 580, r => r["payee"] = new string('あ', 201)),
            Row(Noon, 580));

        result.Errors.ShouldHaveSingleItem().Index.ShouldBe(0);
        result.CreatedIndexes.ShouldBe([1]);
        result.Duplicates.ShouldBeEmpty();
    }

    #endregion

    #region 再送

    [Fact]
    public async Task 同じバッチを送り直しても_二重に登録されない()
    {
        JsonObject[] Rows() => [Row(Noon, 100), Row(Noon, 200), Row("2026-12-06T01:00:00+09:00", 100)];
        var first = await PostBatchAsync(Rows());

        var second = await PostBatchAsync(Rows());

        first.Created.Count.ShouldBe(3);
        second.Created.ShouldBeEmpty();
        second.Duplicates.Select(d => d.Index).ShouldBe([0, 1, 2]);
        second.Duplicates.ShouldAllBe(d => d.Reason == "existing");
        (await GetSavedAsync()).Count.ShouldBe(3);
    }

    [Fact]
    public async Task allowDuplicateを付けた行だけ_重複していても登録する()
    {
        await PostBatchAsync(Row(Noon, 100), Row(Noon, 200));

        var result = await PostBatchAsync(Row(Noon, 100, AllowDuplicate), Row(Noon, 200));

        result.CreatedIndexes.ShouldBe([0]);
        result.Duplicates.ShouldHaveSingleItem().Index.ShouldBe(1);
        (await GetSavedAsync()).Count(t => t.AmountTotal == 100).ShouldBe(2);
    }

    [Fact]
    public async Task 単発の登録は重複を確認しない()
    {
        await PostBatchAsync(Row(Noon, 580));

        var response = await _client.PostAsJsonAsync("/Transaction", Row(Noon, 580), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await GetSavedAsync()).Count.ShouldBe(2);
    }

    #endregion

    #region 同時実行

    [Fact]
    public async Task 同じバッチが同時に届いても_1回分だけ登録する()
    {
        JsonObject[] Rows() => Enumerable.Range(1, 10).Select(i => Row(Noon, i)).ToArray();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PostBatchAsync(Rows())));

        results.Sum(r => r.Created.Count).ShouldBe(10);
        results.Sum(r => r.Duplicates.Count).ShouldBe(70);
        results.ShouldAllBe(r => r.Errors.Count == 0);
        (await GetSavedAsync()).Count.ShouldBe(10);
    }

    [Fact]
    public async Task ほかのユーザーのバッチは待たせない()
    {
        var (other, otherId) = await api.CreateUserClientAsync();
        using (other)
        {
            var result = await api.WithUserLockAsync(otherId, () => PostBatchAsync(Row(Noon, 580)));

            result.Created.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task 先のバッチが終わらなければ_登録せずに409を返し_終われば再送できる()
    {
        var response = await api.WithUserLockAsync(_userId, () => SendAsync(_client, Row(Noon, 580)));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await GetSavedAsync()).ShouldBeEmpty();

        (await PostBatchAsync(Row(Noon, 580))).Created.Count.ShouldBe(1);
    }

    #endregion

    #region 行のエラー

    [Fact]
    public async Task DBへの保存に失敗した行があっても_前後の行は登録する()
    {
        // 存在しないカテゴリは入力の検証では分からず、保存時に外部キー違反になる
        var result = await PostBatchAsync(
            Row(Noon, 100),
            Row(Noon, 200, r => r["userTransactionCategoryId"] = Guid.NewGuid().ToString()),
            Row(Noon, 200),
            Row(Noon, 300));

        var error = result.Errors.ShouldHaveSingleItem();
        error.Index.ShouldBe(1);
        error.Message.ShouldContain("カテゴリID");
        result.CreatedIndexes.ShouldBe([0, 2, 3]);
        (await GetSavedAsync()).Select(t => t.AmountTotal).ShouldBe([100m, 200m, 300m], ignoreOrder: true);
    }

    [Theory]
    [InlineData(108, 100, 8, "Exclusive", true)]
    [InlineData(108, 100, 7.01, "Exclusive", true)] // 1円未満の差は端数とみなす
    [InlineData(108, 100, 7, "Exclusive", false)] // ちょうど1円の差は許容しない
    [InlineData(108, 100, 9, "Exclusive", false)]
    [InlineData(108, 108, 8, "Inclusive", true)]
    [InlineData(108, 108, 8, "Unknown", false)] // 内税なのに税の扱いが不明だと、税額が二重に足される
    [InlineData(108, 90, 0, "NoTax", false)]
    public async Task 支出の合計が計算と合わない行は登録しない(
        double amountTotal, double itemAmount, double taxAmount, string inclusion, bool isAccepted)
    {
        var result = await PostBatchAsync(
            Row(Noon, (decimal)amountTotal, r =>
            {
                SetExclusiveTax(r, (decimal)itemAmount, (decimal)taxAmount);
                r["taxInclusionType"] = inclusion;
            }),
            Row(Noon, 777));

        result.CreatedIndexes.ShouldBe(isAccepted ? [0, 1] : [1]);
        if (!isAccepted)
            result.Errors.ShouldHaveSingleItem().Message.ShouldContain("一致しません");
    }

    [Fact]
    public async Task 収入は_明細の合計と違っていても登録する()
    {
        // 給与の手取り額など、明細の合計と一致しないことがある
        var result = await PostBatchAsync(Row(Noon, 250_000, r =>
        {
            r["type"] = "Income";
            r["items"] = new JsonArray(Item("基本給", 300_000));
        }));

        result.Created.ShouldHaveSingleItem();
        (await GetSavedAsync()).ShouldHaveSingleItem().AmountTotal.ShouldBe(250_000);
    }

    [Fact]
    public async Task カテゴリ以外の理由で保存に失敗したときは_カテゴリのせいにせず_内部の情報も返さない()
    {
        // PostgreSQL の text は NUL 文字を保存できない
        var result = await PostBatchAsync(Row(Noon, 100, r => r["payee"] = "店\0"), Row(Noon, 200));

        result.Errors.ShouldHaveSingleItem().Message.ShouldBe("登録中にエラーが発生しました");
        result.CreatedIndexes.ShouldBe([1]);
    }

    public static TheoryData<string, string> InvalidRows => new()
    {
        { "null", "取引が空です" },
        { """{"type":"Expense","amountTotal":1,"items":[{"name":"品","amount":1}]}""", "取引日時は必須です" },
        { Json(r => r["amountTotal"] = 0), "取引金額は0より大きい値" },
        { Json(r => r["items"] = new JsonArray()), "取引項目は最低1件必要です" },
        { Json(r => r["items"] = null), "items" },
        { Json(r => r["items"] = new JsonArray((JsonNode?)null)), "items[0]" },
        { Json(r => r["items"] = new JsonArray(Item("品", 1), new JsonObject { ["amount"] = 1 })), "items[1]: 項目名は必須です" },
        { Json(r => r["items"]![0]!["amount"] = -1), "items[0]: 金額は0以上" },
        { Json(r => r["taxes"] = new JsonArray(new JsonObject { ["taxRate"] = 101 })), "taxes[0]: 税率" },
        { Json(r => r["shopDetails"] = new JsonObject { ["name"] = new string('あ', 201) }), "shopDetails" },
    };

    [Theory]
    [MemberData(nameof(InvalidRows))]
    public async Task 不正な行は理由を返し_ほかの行は登録する(string rowJson, string expectedMessage)
    {
        var result = await PostBatchAsync(JsonNode.Parse(rowJson)?.AsObject(), Row(Noon, 777));

        var error = result.Errors.ShouldHaveSingleItem();
        error.Index.ShouldBe(0);
        error.Message.ShouldContain(expectedMessage);
        result.CreatedIndexes.ShouldBe([1]);
        (await GetSavedAsync()).ShouldHaveSingleItem().AmountTotal.ShouldBe(777);
    }

    #endregion

    #region リクエスト全体のエラー

    [Theory]
    [InlineData(100, HttpStatusCode.OK, 100)]
    [InlineData(101, HttpStatusCode.BadRequest, 0)]
    [InlineData(0, HttpStatusCode.BadRequest, 0)]
    public async Task 件数は1件から100件まで(int count, HttpStatusCode expectedStatus, int expectedSaved)
    {
        var rows = Enumerable.Range(1, count).Select(i => Row(Noon, i)).ToArray();

        var response = await SendAsync(_client, rows);

        response.StatusCode.ShouldBe(expectedStatus);
        (await GetSavedAsync()).Count.ShouldBe(expectedSaved);
    }

    [Theory]
    [InlineData("""{"transactions":[{"type":"Unknown"}]}""", "transactions[0].type")]
    [InlineData("""{"transactions":null}""", "1件以上")]
    [InlineData("""{"transactions":""", "形式が不正")]
    public async Task 読み取れないリクエストは_理由を付けて400を返す(string body, string expectedMessage)
    {
        var response = await _client.PostAsync(
            "/Transaction/batch", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        json!["message"]!.GetValue<string>().ShouldContain(expectedMessage);
    }

    [Fact]
    public async Task 認証がなければ401を返す()
    {
        using var anonymous = api.CreateAnonymousClient();

        (await SendAsync(anonymous, Row(Noon, 580))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(new[] { "read" }, HttpStatusCode.Forbidden, 0)]
    [InlineData(new[] { "read", "write" }, HttpStatusCode.OK, 1)]
    public async Task APIキーでは書き込みスコープが必要(string[] scopes, HttpStatusCode expectedStatus, int expectedSaved)
    {
        var created = await _client.PostAsJsonAsync("/api/api-keys", new { name = "test", scopes }, Ct);
        created.EnsureSuccessStatusCode();
        var key = (await created.Content.ReadFromJsonAsync<JsonObject>(Ct))!["data"]!["key"]!.GetValue<string>();
        using var client = api.CreateAnonymousClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);

        (await SendAsync(client, Row(Noon, 580))).StatusCode.ShouldBe(expectedStatus);

        (await GetSavedAsync()).Count.ShouldBe(expectedSaved);
    }

    #endregion

    #region ヘルパー

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Item(string name, decimal amount) => new() { ["name"] = name, ["amount"] = amount };

    private static JsonObject Row(string date, decimal amount, Action<JsonObject>? customize = null)
    {
        var row = new JsonObject
        {
            ["type"] = "Expense",
            ["transactionDate"] = date,
            ["amountTotal"] = amount,
            ["payee"] = "店",
            ["taxInclusionType"] = "Inclusive",
            ["items"] = new JsonArray(Item("品", amount)),
        };
        customize?.Invoke(row);
        return row;
    }

    private static void SetExclusiveTax(JsonObject row, decimal itemAmount, decimal taxAmount)
    {
        row["items"] = new JsonArray(Item("品", itemAmount));
        row["taxInclusionType"] = "Exclusive";
        row["taxes"] = new JsonArray(new JsonObject { ["taxAmount"] = taxAmount });
    }

    private static string Json(Action<JsonObject> customize) => Row(Noon, 580, customize).ToJsonString();

    private static void AllowDuplicate(JsonObject row) => row["allowDuplicate"] = true;

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, params JsonObject?[] rows) =>
        client.PostAsJsonAsync("/Transaction/batch", new { transactions = rows }, Ct);

    private Task<BatchResult> PostBatchAsync(params JsonObject?[] rows) => PostBatchAsync(_client, rows);

    private static async Task<BatchResult> PostBatchAsync(HttpClient client, params JsonObject?[] rows)
    {
        var response = await SendAsync(client, rows);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<Envelope>(body, JsonSerializerOptions.Web)!.Data;
    }

    private Task<List<TransactionEntity>> GetSavedAsync() => api.QueryDbAsync(db => db.Transactions
        .AsNoTracking()
        .Include(t => t.Items)
        .Where(t => t.UserId == _userId)
        .ToListAsync(Ct));

    // 応答の形も確かめるため、API の型は使わずに定義する
    private record Envelope(BatchResult Data);

    private record BatchResult(List<CreatedRow> Created, List<DuplicateRow> Duplicates, List<ErrorRow> Errors)
    {
        public IEnumerable<int> CreatedIndexes => Created.Select(c => c.Index);
    }

    private record CreatedRow(int Index, Guid Id);

    private record DuplicateRow(int Index, string Reason, List<Candidate> Candidates);

    private record Candidate(
        Guid Id, string Type, string TransactionDate, decimal AmountTotal,
        string? Payer, string? Payee, string? PaymentMethod, List<string> ItemNames);

    private record ErrorRow(int Index, string Message);

    #endregion
}
