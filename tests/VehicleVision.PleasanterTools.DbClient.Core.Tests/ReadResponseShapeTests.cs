using System.Data;

namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class ReadResponseShapeTests
{
    [Fact]
    public void 表示名の重複があっても非公開列を追加せず数値の保存値を返す()
    {
        const string settings = """
            {"GridColumns":["NumA","Manager","Owner","ClassA","ClassB"],
             "Columns":[{"ColumnName":"NumA","LabelText":"金額","DecimalPlaces":2},
              {"ColumnName":"ClassA","LabelText":"分類"},{"ColumnName":"ClassB","LabelText":"分類"}],
             "ReadColumnAccessControls":[{"ColumnName":"Manager","Users":[19]},
               {"ColumnName":"ClassA","Users":[19]},{"ColumnName":"Title","Users":[19]}]}
            """;
        string[] projection = ["Title", "ClassA", "ClassB", "Manager", "Owner", "NumA"];
        var options = new PleasanterResponseOptions
        {
            Format = PleasanterResponseFormat.KeyValues,
            ColumnOverrides = new Dictionary<string, PleasanterColumnDisplay> { ["NumA"] = new(Value: PleasanterValueDisplay.Value) }
        };
        var shape = new ReadResponseShape(options, projection, settings);
        using var values = new DataTable();
        Type[] types = [typeof(long), typeof(string), typeof(DateTime), typeof(DateTime), typeof(string), typeof(string),
            typeof(string), typeof(int), typeof(string), typeof(long), typeof(int), typeof(decimal), typeof(int), typeof(int),
            typeof(string), typeof(string)];
        foreach (var type in types)
        {
            values.Columns.Add($"Column{values.Columns.Count}", type);
        }
        var date = new DateTime(2026, 12, 29, 9, 0, 0);
        values.Rows.Add(1L, "非公開", date, date, null, null, null, null, null, null, 0,
            12.345m, 91, 7, "非公開", "公開");
        using var reader = values.CreateDataReader();
        Assert.True(reader.Read());
        var fields = new[] { "NumA", "Manager", "Owner", "ClassA", "ClassB" }
            .Select(name => ExtendedColumn.ParseGridColumn(PleasanterTable.Results, name)).ToArray();
        var records = new List<PleasanterRecord> { PleasanterDbClient.ProjectRecord(reader, "ResultId", fields,
            ExtendedColumn.ReadSettings(settings), new(TimeZoneInfo.Utc, null, null), new(settings, 7, 0, "[]", 1), shape: shape) };

        Assert.Equal([7], shape.UserIds);
        shape.Apply(records, new Dictionary<int, string> { [7] = "担当者" });
        var record = Assert.Single(records);
        Assert.False(record.ApiData!.ContainsKey("Manager"));
        Assert.False(record.ApiData.ContainsKey("Title"));
        Assert.Equal("担当者", record.ApiData["Owner"]);
        Assert.Equal("公開", record.ApiData["分類"]);
        Assert.Equal(12.345m, record.ApiData["金額"]);
        Assert.Equal(12.35m, record.Fields["NumA"]);
    }
}
