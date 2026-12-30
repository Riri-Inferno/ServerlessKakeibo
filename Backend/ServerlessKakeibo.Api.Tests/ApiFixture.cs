using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ServerlessKakeibo.Api.Infrastructure.Data;
using ServerlessKakeibo.Api.Infrastructure.Data.Entities;
using ServerlessKakeibo.Api.Infrastructure.Data.Interfaces;
using ServerlessKakeibo.Api.Service.Interface;
using Testcontainers.PostgreSql;

namespace ServerlessKakeibo.Api.Tests;

/// <summary>
/// 使い捨ての PostgreSQL コンテナと、それにつないだ API を起動する（Docker が必要）
/// </summary>
/// <remarks>
/// DB はテスト間で共有する。データが混ざらないように、テストごとに新しいユーザーを作って使う。
/// </remarks>
public sealed class ApiFixture : IAsyncLifetime
{
    // 本番と同じメジャーバージョン（docker-compose.yml）に合わせる
    private readonly PostgreSqlContainer _db = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private WebApplicationFactory<Program>? _factory;

    private WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException("初期化されていません");

    public async ValueTask InitializeAsync()
    {
        await _db.StartAsync();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", _db.GetConnectionString());
            builder.UseSetting("Authentication:Jwt:SecretKey", "test-only-secret-key-0123456789-0123456789");
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory != null)
            await _factory.DisposeAsync();
        await _db.DisposeAsync();
    }

    public HttpClient CreateAnonymousClient() => Factory.CreateClient();

    /// <summary>
    /// 新しいユーザーを作り、そのユーザーでログインした状態のクライアントを返す
    /// </summary>
    public async Task<(HttpClient Client, Guid UserId)> CreateUserClientAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();

        var user = new UserEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "テストユーザー",
            TenantId = Guid.NewGuid(),
        };
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var token = scope.ServiceProvider.GetRequiredService<IJwtTokenService>().GenerateToken(user);
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, user.Id);
    }

    /// <summary>
    /// ユーザーのロックを保持したまま処理を実行する（別のバッチが処理中の状態を作る）
    /// </summary>
    public async Task<T> WithUserLockAsync<T>(Guid userId, Func<Task<T>> action)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await using var userLock = await scope.ServiceProvider.GetRequiredService<IUserLock>()
            .AcquireAsync(userId, TimeSpan.FromSeconds(5));
        return await action();
    }

    /// <summary>
    /// DB を直接読む
    /// </summary>
    public async Task<T> QueryDbAsync<T>(Func<ApplicationDbContext, Task<T>> query)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }
}
