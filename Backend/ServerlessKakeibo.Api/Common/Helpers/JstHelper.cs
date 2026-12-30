using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerlessKakeibo.Api.Common.Helpers;

/// <summary>
/// 日本時間のヘルパー
/// </summary>
public static class JstHelper
{
    /// <summary>
    /// 日本時間のオフセット（夏時間がないので固定）
    /// </summary>
    public static readonly TimeSpan Offset = TimeSpan.FromHours(9);

    /// <summary>
    /// 指定日時を含む日本時間の1日を、UTC の範囲（開始以上・終了未満）で返す
    /// </summary>
    public static (DateTimeOffset Start, DateTimeOffset End) GetDayRangeUtc(DateTimeOffset value)
    {
        var start = new DateTimeOffset(value.ToOffset(Offset).Date, Offset).ToUniversalTime();
        return (start, start.AddDays(1));
    }
}

/// <summary>
/// DateTimeOffset を日本時間（+09:00）で書き出す JsonConverter
/// </summary>
public class DateTimeOffsetJstJsonConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
        => reader.GetDateTimeOffset();

    public override void Write(
        Utf8JsonWriter writer,
        DateTimeOffset value,
        JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToOffset(JstHelper.Offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz"));
}
