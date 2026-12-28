using System.Data;
using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class ColumnReadAccessTests
{
    [Theory]
    [InlineData("""{"Users":[7]}""", true)]
    [InlineData("""{"Users":[-1]}""", true)]
    [InlineData("""{"Users":[9]}""", false)]
    [InlineData("""{"Depts":[2]}""", true)]
    [InlineData("""{"Depts":[3]}""", false)]
    [InlineData("""{"Groups":[4]}""", true)]
    [InlineData("""{"Groups":[5]}""", false)]
    [InlineData("""{"Type":"Read, Update"}""", true)]
    [InlineData("""{"Type":5}""", true)]
    [InlineData("""{"Type":9}""", false)]
    [InlineData("""{"Users":[9],"Groups":[4],"Type":9}""", true)]
    [InlineData("""{"Depts":[9],"Groups":[5],"Type":9}""", false)]
    [InlineData("""{"RecordUsers":["Owner"]}""", true)]
    [InlineData("""{"RecordUsers":["Creator","Updator"]}""", false)]
    [InlineData("""{"RecordUsers":["Owner"],"Type":9}""", true)]
    [InlineData("""{"RecordUsers":["Unknown"]}""", false)]
    [InlineData("""{"Depts":[],"Type":0}""", true)]
    [InlineData("""{"AllowedUsers":["7"]}""", false)]
    [InlineData("""{"Unknown":true}""", false)]
    public void 項目ごとに本人と権限を評価する(string settings, bool expected)
    {
        var acl = new ColumnReadAccess(
            """{"ReadColumnAccessControls":[{"ColumnName":"Title",""" + settings[1..] + "]}",
            7, 2, "[4]", 5);

        Assert.Equal(expected, acl.Allows("Title", RecordUser.Owner));
        Assert.True(acl.Allows("CreatedTime", RecordUser.None));
    }

    [Fact]
    public void ロールの条件はレコードごとに変わる()
    {
        var acl = new ColumnReadAccess(
            """{"ReadColumnAccessControls":[{"ColumnName":"Num001","RecordUsers":["Manager"]}]}""",
            7, 0, "[]", 1);

        var fields = new[] { "Num001", "Num002" }.Select(ExtendedColumn.Parse).ToArray();
        var values = new DataTable();
        values.Columns.Add("Num001", typeof(decimal));
        values.Columns.Add("Num002", typeof(decimal));
        values.Rows.Add(5m, 10m);
        using var reader = values.CreateDataReader();
        Assert.True(reader.Read());
        var settings = ExtendedColumn.ReadSettings("""{"GridColumns":["Num001","Num002"]}""");
        var times = new RecordTimeConverter(TimeZoneInfo.Utc, null, null);

        var allowed = ExtendedColumn.ReadFields(reader, fields, settings, times, acl, RecordUser.Manager, 0);
        var denied = ExtendedColumn.ReadFields(reader, fields, settings, times, acl, RecordUser.None, 0);

        Assert.Equal(5m, allowed["Num001"]);
        Assert.False(denied.ContainsKey("Num001"));
        Assert.Equal(10m, denied["Num002"]);
    }

    [Fact]
    public void 同じ列に複数のルールがある場合は値を許可しない()
    {
        var access = new ColumnReadAccess(
            """{"ReadColumnAccessControls":[{"ColumnName":"Title","Users":[7]},{"ColumnName":"TITLE","Users":[9]}]}""",
            7, 2, "[4]", 5);
        Assert.False(access.Allows("Title", RecordUser.None));
    }

    [Fact]
    public void 標準項目と追加項目を同じ判定で除外する()
    {
        var siteSettings = """
            {
                "GridColumns": ["Class001", "Num001"],
                "ReadColumnAccessControls": [
                    {"ColumnName":"IssueId","Users":[19]},
                    {"ColumnName":"Title","Users":[19]},
                    {"ColumnName":"CreatedTime","Groups":[2]},
                    {"ColumnName":"UpdatedTime","RecordUsers":["Owner"]},
                    {"ColumnName":"Class001","RecordUsers":["Manager"]}
                ]
            }
            """;
        var access = new ColumnReadAccess(siteSettings, 7, 0, "[]", 1);
        var values = new DataTable();
        var types = new[] { typeof(long), typeof(string), typeof(DateTime), typeof(DateTime),
            typeof(string), typeof(string), typeof(string), typeof(int), typeof(string), typeof(long),
            typeof(int), typeof(string), typeof(decimal) };
        foreach (var type in types)
        {
            values.Columns.Add($"Column{values.Columns.Count}", type);
        }

        var date = new DateTime(2026, 12, 28, 1, 0, 0);
        values.Rows.Add(9876L, "非公開タイトル", date, date, null, null, null, null, null, null,
            (int)RecordUser.Owner, "非公開分類", 9.5m);
        using var reader = values.CreateDataReader();
        Assert.True(reader.Read());
        var fields = new[] { ExtendedColumn.Parse("Class001"), ExtendedColumn.Parse("Num001") };

        var result = PleasanterDbClient.ProjectRecord(reader, "IssueId", fields,
            ExtendedColumn.ReadSettings(siteSettings), new(TimeZoneInfo.Utc, null, "Asia/Tokyo"), access);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));

        Assert.False(json.RootElement.TryGetProperty("Id", out _));
        Assert.False(json.RootElement.TryGetProperty("Title", out _));
        Assert.False(json.RootElement.TryGetProperty("CreatedTime", out _));
        Assert.Equal(10, result.UpdatedTime!.Value.Hour);
        Assert.False(result.Fields.ContainsKey("Class001"));
        Assert.Equal(10m, result.Fields["Num001"]);
    }

    [Theory]
    [InlineData("""{"ReadColumnAccessControls":{"ColumnName":"Title"}}""")]
    [InlineData("""{"ReadColumnAccessControls":[{"Users":[7]}]}""")]
    [InlineData("""{"ReadColumnAccessControls":[{"ColumnName":"Title","Users":[8],"users":[7]}]}""")]
    public void 設定を列に安全に対応付けられない場合は中断する(string settings)
    {
        Assert.Throws<JsonException>(() => new ColumnReadAccess(settings, 7, 2, "[4]", 5));
    }
}
