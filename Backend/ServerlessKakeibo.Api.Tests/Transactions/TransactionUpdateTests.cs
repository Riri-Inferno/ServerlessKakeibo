using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace ServerlessKakeibo.Api.Tests.Transactions;

/// <summary>
/// PUT /Transaction/{id} の合計金額（登録と同じルールで決まること）
/// </summary>
public class TransactionUpdateTests(ApiFixture api) : IClassFixture<ApiFixture>, IAsyncLifetime
{
    private HttpClient _client = default!;

    public async ValueTask InitializeAsync() => (_client, _) = await api.CreateUserClientAsync();

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(null, 250_000)] // 省略したら今の金額のまま
    [InlineData(260_000, 260_000)]
    public async Task 収入の合計は_明細から計算し直さない(int? amountTotal, int expected)
    {
        var id = await CreateAsync("Income", 250_000, Item("基本給", 300_000));

        var response = await UpdateAsync(id, amountTotal, Item("基本給", 300_000));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await GetAmountAsync(id)).ShouldBe(expected);
    }

    [Fact]
    public async Task 明細のない収入も更新できる()
    {
        var id = await CreateAsync("Income", 250_000);

        var response = await UpdateAsync(id, amountTotal: null);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await GetAmountAsync(id)).ShouldBe(250_000);
    }

    [Fact]
    public async Task 収入の合計を0にする更新は_400を返し_元の取引を残す()
    {
        var id = await CreateAsync("Income", 250_000);

        var response = await UpdateAsync(id, amountTotal: 0);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await GetAmountAsync(id)).ShouldBe(250_000);
    }

    [Fact]
    public async Task 支出の合計は_送られた値ではなく品目から計算する()
    {
        var id = await CreateAsync("Expense", 100, Item("品", 100));

        var response = await UpdateAsync(id, amountTotal: 999, Item("品", 120));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await GetAmountAsync(id)).ShouldBe(120);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Item(string name, decimal amount) => new() { ["name"] = name, ["amount"] = amount };

    private async Task<Guid> CreateAsync(string type, decimal amountTotal, params JsonNode[] items)
    {
        var response = await _client.PostAsJsonAsync("/Transaction", new JsonObject
        {
            ["type"] = type,
            ["transactionDate"] = "2026-12-25",
            ["amountTotal"] = amountTotal,
            ["items"] = new JsonArray(items),
        }, Ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        return body!["data"]!["transactionId"]!.GetValue<Guid>();
    }

    private Task<HttpResponseMessage> UpdateAsync(Guid id, decimal? amountTotal, params JsonNode[] items)
    {
        var request = new JsonObject
        {
            ["transactionDate"] = "2026-12-25",
            ["items"] = new JsonArray(items),
        };
        if (amountTotal != null)
            request["amountTotal"] = amountTotal;
        return _client.PutAsJsonAsync($"/Transaction/{id}", request, Ct);
    }

    private Task<decimal?> GetAmountAsync(Guid id) => api.QueryDbAsync(db => db.Transactions
        .Where(t => t.Id == id)
        .Select(t => t.AmountTotal)
        .SingleAsync(Ct));
}
