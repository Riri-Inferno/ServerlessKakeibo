using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using ServerlessKakeibo.Api.Service.Authentication.OAuth;
using ServerlessKakeibo.Api.Application.Authentication;
using ServerlessKakeibo.Api.Application.Authentication.Usecases;
using ServerlessKakeibo.Api.Application.ReceiptParsing;
using ServerlessKakeibo.Api.Application.ReceiptParsing.UseCase;
using ServerlessKakeibo.Api.Application.Transaction;
using ServerlessKakeibo.Api.Application.Transaction.Usecases;
using ServerlessKakeibo.Api.Application.TransactionQuery;
using ServerlessKakeibo.Api.Application.TransactionQuery.Usecases;
using ServerlessKakeibo.Api.Application.TransactionUpdate;
using ServerlessKakeibo.Api.Common.Settings;
using ServerlessKakeibo.Api.Domain.Receipt.Services;
using ServerlessKakeibo.Api.Domain.Transaction.Services;
using ServerlessKakeibo.Api.Domain.User.Services;
using ServerlessKakeibo.Api.Infrastructure.Data;
using ServerlessKakeibo.Api.Infrastructure.Data.Interfaces;
using ServerlessKakeibo.Api.Infrastructure.Repository;
using ServerlessKakeibo.Api.Infrastructure.Repository.Interfaces;
using ServerlessKakeibo.Api.Service;
using ServerlessKakeibo.Api.Service.Interface;
using ServerlessKakeibo.Api.Application.TransactionSummary;
using ServerlessKakeibo.Api.Application.TransactionSummary.Usecases;
using ServerlessKakeibo.Api.Application.TransactionExport.Usecases;
using ServerlessKakeibo.Api.Application.TransactionExport;
using ServerlessKakeibo.Api.Application.Statistics.Usecases;
using ServerlessKakeibo.Api.Application.Statistics;
using ServerlessKakeibo.Api.Application.UserSettings.Usecases;
using ServerlessKakeibo.Api.Application.UserSettings;
using ServerlessKakeibo.Api.Common.Helpers;
using ServerlessKakeibo.Api.Application.UserData.Usecases;
using ServerlessKakeibo.Api.Application.UserData;
using ServerlessKakeibo.Api.Application.TransactionCategory.Usecases;
using ServerlessKakeibo.Api.Application.TransactionCategory;
using ServerlessKakeibo.Api.Application.ItemCategory;
using ServerlessKakeibo.Api.Application.ItemCategory.Usecases;
using ServerlessKakeibo.Api.Application.IncomeItemCategory.Usecases;
using ServerlessKakeibo.Api.Application.IncomeItemCategory;
using ServerlessKakeibo.Api.Application.ApiKey;
using ServerlessKakeibo.Api.Application.ApiKey.Usecases;
using ServerlessKakeibo.Api.Common.Authorization;
using ServerlessKakeibo.Api.Service.Authentication.ApiKey;
using Microsoft.AspNetCore.Authorization;

var builder = WebApplication.CreateBuilder(args);

// JSONシリアライズ時にEnumを文字列にする
builder.Services
    .AddControllers()
    .AddJsonOptions(opt =>
    {
        opt.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        opt.JsonSerializerOptions.Converters.Add(new DateTimeOffsetUtcJsonConverter());
        opt.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    });

// ApiController の自動 ModelState 400 応答を抑制して、コントローラーで独自ハンドリングする
builder.Services.Configure<ApiBehaviorOptions>(options =>
{
    options.SuppressModelStateInvalidFilter = true;
});

// HTTP クライアントなど
builder.Services.AddHttpClient();

// 設定バインド
builder.Services.Configure<GcpAuthSettings>(
    builder.Configuration.GetSection("GcpAuth"));
builder.Services.Configure<VertexAiSettings>(
    builder.Configuration.GetSection("VertexAi"));
builder.Services.Configure<GoogleAiStudioSettings>(
    builder.Configuration.GetSection("GoogleAiStudio"));
builder.Services.Configure<GcpStorageSettings>(
    builder.Configuration.GetSection("GcpStorage"));

#region Authentication settings
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        var jwtSettings = builder.Configuration.GetSection("Authentication:Jwt");
        var secretKey = jwtSettings["SecretKey"];

        if (string.IsNullOrWhiteSpace(secretKey))
        {
            throw new InvalidOperationException("JWT SecretKey が設定されていません");
        }

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings["Issuer"],
            ValidAudience = jwtSettings["Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(secretKey)
            ),
            ClockSkew = TimeSpan.Zero
        };

        // JWT 専用のエンドポイントに API キーが来た場合も、401 の理由を本文で返す
        options.Events = new JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                if (await ApiKeyErrorResponder.TryWriteUnauthorizedAsync(context.HttpContext))
                {
                    context.HandleResponse();
                }
            }
        };
    })
    .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationDefaults.AuthenticationScheme,
        _ => { })
    // OAuth の連携経由のトークン（MCP サーバーがトークン交換で受け取る、backend 宛ての短命な JWT）。
    // 署名はログイン用の JWT と同じ鍵で、宛先（aud）を分けて、ログイン用の JWT としては通らないようにする
    .AddJwtBearer(OAuthDelegatedDefaults.AuthenticationScheme, options =>
    {
        var jwtSettings = builder.Configuration.GetSection("Authentication:Jwt");
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings["Issuer"],
            ValidAudience = OAuthDelegatedDefaults.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtSettings["SecretKey"]!)
            ),
            ClockSkew = TimeSpan.Zero,
            // ApiKeyScopeHandler が、この認証方式のときだけスコープを判定する
            AuthenticationType = OAuthDelegatedDefaults.AuthenticationScheme,
        };

        options.Events = new JwtBearerEvents
        {
            // 同じエンドポイントで API キーが失敗した場合は、ApiKeyErrorResponder が 401 の本文を書く。
            // その後にこの認証方式が 401 を書こうとすると応答が壊れるので、書かれていれば何もしない
            OnChallenge = async context =>
            {
                if (await ApiKeyErrorResponder.TryWriteUnauthorizedAsync(context.HttpContext) ||
                    context.Response.HasStarted)
                {
                    context.HandleResponse();
                }
            },
            // スコープ不足の理由を本文で返す（MCP サーバー経由で AI に伝える）
            OnForbidden = async context =>
            {
                // 同じエンドポイントの API キー（ApiKeyErrorResponder）と重ならないよう、この認証方式で通ったときだけ書く
                var isOAuth = context.HttpContext.User.Identities.Any(i =>
                    i.IsAuthenticated && i.AuthenticationType == OAuthDelegatedDefaults.AuthenticationScheme);
                if (!isOAuth || context.Response.HasStarted) return;
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(JsonSerializer.Serialize(
                    ServerlessKakeibo.Api.Contracts.ApiResponse<object>.Fail(
                        ServerlessKakeibo.Api.Contracts.Enums.ApiStatus.Forbidden,
                        "連携で許可されたスコープが不足しています（書き込みには、連携をやり直して書き込みも許可してください）"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                    {
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    }));
            }
        };
    });

// API キー用の認可ポリシー
// 認証スキームが ApiKey のときだけ scope を要求し、JWT は素通りさせる
builder.Services.AddAuthorization(opts =>
{
    opts.AddPolicy(ApiKeyAuthenticationDefaults.ReadPolicy,
        p => p.AddRequirements(new ApiKeyScopeRequirement("read")));
    opts.AddPolicy(ApiKeyAuthenticationDefaults.WritePolicy,
        p => p.AddRequirements(new ApiKeyScopeRequirement("write")));
});

builder.Services.AddSingleton<IAuthorizationHandler, ApiKeyScopeHandler>();

// Claude などの MCP クライアント向けの OAuth 認可サーバー（OAuth セクションが未設定なら無効）
builder.Services.AddSeleneOAuthServer(builder.Configuration, builder.Environment);
#endregion

// DI 登録
#region Services
builder.Services.AddScoped<IGcpAuthService, GcpAuthService>();
builder.Services.AddScoped<IVertexAiService, VertexAiService>();
builder.Services.AddScoped<IGoogleAiStudioService, GoogleAiStudioService>();
builder.Services.AddScoped<IJwtTokenService, JwtTokenService>();
builder.Services.AddScoped<IGcpStorageService, GcpStorageService>();
builder.Services.AddScoped<IGcpStorageService, GcpStorageService>();
builder.Services.AddSingleton<IPasswordHashService, PasswordHashService>();
builder.Services.AddSingleton<IGitHubAuthService, GitHubAuthService>();
builder.Services.AddScoped<ICategoryInitializationService, CategoryInitializationService>();
#endregion

#region UseCases
builder.Services.AddScoped<IReceiptParsingUseCase, ReceiptParsingInteractor>();
builder.Services.AddScoped<ITransactionQueryUseCase, TransactionQueryInteractor>();
builder.Services.AddScoped<ITransactionCreateUseCase, TransactionCreateInteractor>();
builder.Services.AddScoped<ITransactionBatchCreateUseCase, TransactionBatchCreateInteractor>();
builder.Services.AddScoped<ITransactionUpdateUseCase, TransactionUpdateInteractor>();
builder.Services.AddScoped<ITransactionDeleteUseCase, TransactionDeleteInteractor>();
builder.Services.AddScoped<IGoogleLoginUseCase, GoogleLoginInteractor>();
builder.Services.AddScoped<IRefreshTokenUseCase, RefreshTokenInteractor>();
builder.Services.AddScoped<IMonthlySummaryUseCase, MonthlySummaryInteractor>();
builder.Services.AddScoped<ITransactionAttachReceiptUseCase, TransactionAttachReceiptInteractor>();
builder.Services.AddScoped<IGetReceiptImageUrlUseCase, GetReceiptImageUrlInteractor>();
builder.Services.AddScoped<ITransactionExportUseCase, TransactionExportInteractor>();
builder.Services.AddScoped<IStatisticsUseCase, StatisticsInteractor>();
builder.Services.AddScoped<IGetUserSettingsUseCase, GetUserSettingsInteractor>();
builder.Services.AddScoped<IUpdateUserSettingsUseCase, UpdateUserSettingsInteractor>();
builder.Services.AddScoped<IDeleteAllTransactionsUseCase, DeleteAllTransactionsInteractor>();
builder.Services.AddScoped<IGitHubLoginUseCase, GitHubLoginInteractor>();
builder.Services.AddScoped<IGetTransactionCategoriesUseCase, GetTransactionCategoriesInteractor>();
builder.Services.AddScoped<ICreateTransactionCategoryUseCase, CreateTransactionCategoryInteractor>();
builder.Services.AddScoped<IUpdateTransactionCategoryUseCase, UpdateTransactionCategoryInteractor>();
builder.Services.AddScoped<IDeleteTransactionCategoryUseCase, DeleteTransactionCategoryInteractor>();
builder.Services.AddScoped<IRestoreTransactionCategoryUseCase, RestoreTransactionCategoryInteractor>();
builder.Services.AddScoped<IResetTransactionCategoriesToMasterUseCase, ResetTransactionCategoriesToMasterInteractor>();
builder.Services.AddScoped<IUpdateTransactionCategoryOrderUseCase, UpdateTransactionCategoryOrderInteractor>();
builder.Services.AddScoped<IGetItemCategoriesUseCase, GetItemCategoriesInteractor>();
builder.Services.AddScoped<ICreateItemCategoryUseCase, CreateItemCategoryInteractor>();
builder.Services.AddScoped<IUpdateItemCategoryUseCase, UpdateItemCategoryInteractor>();
builder.Services.AddScoped<IDeleteItemCategoryUseCase, DeleteItemCategoryInteractor>();
builder.Services.AddScoped<IRestoreItemCategoryUseCase, RestoreItemCategoryInteractor>();
builder.Services.AddScoped<IResetItemCategoriesToMasterUseCase, ResetItemCategoriesToMasterInteractor>();
builder.Services.AddScoped<IUpdateItemCategoryOrderUseCase, UpdateItemCategoryOrderInteractor>();
builder.Services.AddScoped<IGetIncomeItemCategoriesUseCase, GetIncomeItemCategoriesInteractor>();
builder.Services.AddScoped<ICreateIncomeItemCategoryUseCase, CreateIncomeItemCategoryInteractor>();
builder.Services.AddScoped<IUpdateIncomeItemCategoryUseCase, UpdateIncomeItemCategoryInteractor>();
builder.Services.AddScoped<IDeleteIncomeItemCategoryUseCase, DeleteIncomeItemCategoryInteractor>();
builder.Services.AddScoped<IRestoreIncomeItemCategoryUseCase, RestoreIncomeItemCategoryInteractor>();
builder.Services.AddScoped<IResetIncomeItemCategoriesToMasterUseCase, ResetIncomeItemCategoriesToMasterInteractor>();
builder.Services.AddScoped<IUpdateIncomeItemCategoryOrderUseCase, UpdateIncomeItemCategoryOrderInteractor>();
builder.Services.AddScoped<ICreateApiKeyUseCase, CreateApiKeyInteractor>();
builder.Services.AddScoped<IListApiKeysUseCase, ListApiKeysInteractor>();
builder.Services.AddScoped<IRevokeApiKeyUseCase, RevokeApiKeyInteractor>();
#endregion

#region DomainServices
builder.Services.AddScoped<TransactionDomainService>();
builder.Services.AddScoped<UserDomainService>();
builder.Services.AddScoped<ReceiptEvaluatorService>();
#endregion

#region Repositories
// Npgsql 10 から GSS 暗号化を既定で試みるため、Kerberos のライブラリがないイメージでは起動時にエラーが出る。
// Kerberos は使わないので無効にする（https://www.npgsql.org/doc/release-notes/10.0.html）
var connectionString = new NpgsqlConnectionStringBuilder(
    builder.Configuration.GetConnectionString("DefaultConnection"))
{
    GssEncryptionMode = GssEncryptionMode.Disable
}.ConnectionString;

builder.Services.AddDbContext<ApplicationDbContext>(opts =>
{
    opts.UseNpgsql(connectionString);
    // OAuth 認可サーバー（OpenIddict）のテーブルを同じ DB に置く
    opts.UseOpenIddict();
});

// Readiness 用に DB 接続チェックを登録
builder.Services.AddHealthChecks()
    .AddDbContextCheck<ApplicationDbContext>("database");

builder.Services.AddScoped<ITransactionRepository, TransactionRepository>();
builder.Services.AddScoped(typeof(IGenericReadRepository<>), typeof(GenericReadRepository<>));
builder.Services.AddScoped(typeof(IGenericWriteRepository<>), typeof(GenericWriteRepository<>));
builder.Services.AddScoped<ITransactionHelper, TransactionHelper>();
builder.Services.AddScoped<IUserLock, UserLock>();
builder.Services.AddScoped<IUserExternalLoginRepository, UserExternalLoginRepository>();
builder.Services.AddScoped<IUserSettingsRepository, UserSettingsRepository>();
builder.Services.AddScoped<ICategoryMasterRepository, CategoryMasterRepository>();
builder.Services.AddScoped<IUserTransactionCategoryRepository, UserTransactionCategoryRepository>();
builder.Services.AddScoped<IUserItemCategoryRepository, UserItemCategoryRepository>();
builder.Services.AddScoped<IUserIncomeItemCategoryRepository, UserIncomeItemCategoryRepository>();
#endregion

#region CORS settings
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        // 環境変数からAllowedOriginsを取得
        var allowedOrigins = builder.Configuration
            .GetSection("AllowedOrigins")
            .Get<string[]>() ?? Array.Empty<string>();

        if (builder.Environment.IsDevelopment())
        {
            // 開発環境: 設定されたOrigin + localhost
            policy.SetIsOriginAllowed(origin =>
            {
                if (string.IsNullOrWhiteSpace(origin))
                    return false;

                // 設定されたOrigin
                if (allowedOrigins.Any(allowed => 
                    origin.Equals(allowed, StringComparison.OrdinalIgnoreCase)))
                    return true;

                // ローカルホスト
                if (origin.StartsWith("http://localhost") ||
                    origin.StartsWith("http://127.0.0.1"))
                    return true;

                // プライベートIP
                if (origin.StartsWith("http://10.") ||
                    origin.StartsWith("http://192.168."))
                    return true;

                return false;
            });
        }
        else
        {
            // 本番環境: 設定されたOriginのみ
            policy.WithOrigins(allowedOrigins);
        }

        policy.AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials()
              .WithExposedHeaders("*");
    });
});
#endregion

#region Swagger settings
// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "ServerlessKakeibo API",
        Version = "v1"
    });
    c.EnableAnnotations();

    // SwaggerでJWT認証を有効化
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: \"Bearer {token}\"",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    // Swashbuckle 10（Microsoft.OpenApi 2.x）から、スキームはドキュメントを通した参照で指定する
    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});
#endregion

var app = builder.Build();

#region Middlewares
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "ServerlessKakeibo API v1");
        c.RoutePrefix = string.Empty;
    });
}

app.UseCors("AllowAll");

// OAuth のメタデータが https のエンドポイントを返すように、公開ホスト名のリクエストを https として扱う
app.UseSeleneOAuthPublicScheme();

app.UseHttpsRedirection();
app.UseRouting();

// 認証・認可
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
#endregion

#region Health check
// Liveness: プロセス生存確認のみ。DB 等の依存はチェックしない
app.MapGet("/health", () => Results.Ok(new { status = "Healthy", timestamp = DateTime.UtcNow }))
   .WithTags("System")
   .ExcludeFromDescription();

// Readiness: DB 接続を含む依存先チェック。失敗時は 503 を返す
app.MapHealthChecks("/ready");
#endregion

// 起動時にDBマイグレーションを自動実行
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.Migrate();
}

app.Run();

#region JSON Converters
/// <summary>
/// DateTimeOffset を常に UTC として扱う JsonConverter
/// </summary>
public class DateTimeOffsetUtcJsonConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        var stringValue = reader.GetString();

        if (string.IsNullOrWhiteSpace(stringValue))
            throw new JsonException("DateTimeOffset の値が空です");

        return DateTimeHelper.ParseAsUtc(stringValue);
    }

    public override void Write(
        Utf8JsonWriter writer,
        DateTimeOffset value,
        JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToUniversalTime().ToString("o"));
    }
}
#endregion

// 統合テスト用のパーシャルクラス
public partial class Program { }
