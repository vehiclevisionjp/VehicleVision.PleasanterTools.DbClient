using System.Data;

namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class ExtendedColumnTests
{
    [Theory]
    [InlineData("ClassA", "nvarchar")]
    [InlineData("Class001", "character varying")]
    [InlineData("Num042", "numeric")]
    [InlineData("Date001", "timestamp without time zone")]
    [InlineData("Date001", "datetime")]
    [InlineData("Check001", "tinyint")]
    [InlineData("Description1000", "longtext")]
    public void 対応する列名と型を受け付ける(string name, string type)
    {
        Assert.True(ExtendedColumn.Parse(name).MatchesType(type));
    }

    [Theory]
    [InlineData("Password")]
    [InlineData("Attachments001")]
    [InlineData("Class000")]
    [InlineData("Class001\"")]
    [InlineData("Num001`")]
    [InlineData("ClassA\n")]
    public void 対象外の列名を拒否する(string name)
    {
        Assert.Throws<ArgumentException>(() => ExtendedColumn.Parse(name));
    }

    [Fact]
    public void サイトで有効な項目だけを型付きで返す()
    {
        var settings = ExtendedColumn.ReadSettings("""
            {"editorColumnHash":{"General":["ClassA","Num001"],"Tab001":["Date001"]},
             "GridColumns":["Check001"],"Columns":[{"ColumnName":"Description001"},{"ColumnName":"Num001","DecimalPlaces":1}]}
            """);
        var fields = new[] { "ClassA", "Num001", "Date001", "Check001", "Description001" }
            .Select(ExtendedColumn.Parse).ToArray();
        var row = new DataTable();
        for (var index = 0; index < 7; index++)
        {
            row.Columns.Add();
        }

        row.Columns.Add("ClassA", typeof(string));
        row.Columns.Add("Num001", typeof(decimal));
        row.Columns.Add("Date001", typeof(DateTime));
        row.Columns.Add("Check001", typeof(ulong));
        row.Columns.Add("Description001", typeof(string));
        row.Rows.Add(null, null, null, null, null, null, null,
            DBNull.Value, 42.5m, new DateTime(2026, 12, 28, 1, 0, 0), 1UL, "excluded");

        using var reader = row.CreateDataReader();
        Assert.True(reader.Read());
        var values = ExtendedColumn.ReadFields(reader, fields, settings, new(TimeZoneInfo.Utc, null, "Asia/Tokyo"),
            new("{}", 7, 0, "[]", 0), RecordUser.None, firstOrdinal: 7);

        Assert.Equal(4, values.Count);
        Assert.Null(values["ClassA"]);
        Assert.Equal(42.5m, Assert.IsType<decimal>(values["Num001"]));
        var date = Assert.IsType<DateTimeOffset>(values["Date001"]);
        Assert.Equal(10, date.Hour);
        Assert.Equal(TimeSpan.FromHours(9), date.Offset);
        Assert.True(Assert.IsType<bool>(values["Check001"]));
        Assert.False(ExtendedColumn.Parse("Date001").MatchesType("varchar"));
    }

    [Theory]
    [InlineData("+09:00", 540)]
    [InlineData("-04:30", -270)]
    public void 固定オフセットのデータベース設定を解釈する(string zone, int minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), RecordTimeConverter.ResolveDatabaseZone(zone).BaseUtcOffset);
    }
}
