using VehicleVision.PleasanterTools.DbClient;

namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class RecordTimeConverterTests
{
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    [Theory]
    [InlineData("America/Los_Angeles", 1, -8)]
    [InlineData("Pacific Standard Time", 7, -7)]
    public void 利用者の地域と日付に対応したオフセットを返す(string zoneId, int month, int offsetHours)
    {
        var converter = new RecordTimeConverter(Tokyo, null, zoneId);
        var value = converter.Convert(new DateTime(2026, month, 15, 9, 0, 0));

        Assert.Equal(TimeSpan.FromHours(offsetHours), value.Offset);
        Assert.Equal(new DateTime(2026, month, 15, 0, 0, 0, DateTimeKind.Utc), value.UtcDateTime);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void 表示先の指定がなければデータベースのゾーンで返す(string? userZone)
    {
        var converter = new RecordTimeConverter(Tokyo, TimeZoneInfo.Utc, userZone);
        var value = converter.Convert(new DateTime(2026, 12, 28, 10, 5, 0));

        Assert.Equal(TimeSpan.FromHours(9), value.Offset);
        Assert.Equal(19, value.Hour);
    }
}
