using System.Globalization;

namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class NumericColumnSettingsTests
{
    [Theory]
    [InlineData("{}", "1.25", "1")]
    [InlineData("{}", "-1.5", "-2")]
    [InlineData("""{"DecimalPlaces":2}""", "1.235", "1.24")]
    [InlineData("""{"DecimalPlaces":2,"RoundingType":"10"}""", "-1.235", "-1.24")]
    [InlineData("""{"DecimalPlaces":1,"RoundingType":20}""", "-1.23", "-1.2")]
    [InlineData("""{"DecimalPlaces":1,"RoundingType":20}""", "1.23", "1.3")]
    [InlineData("""{"DecimalPlaces":1,"RoundingType":30}""", "-1.29", "-1.2")]
    [InlineData("""{"DecimalPlaces":1,"RoundingType":30}""", "1.29", "1.2")]
    [InlineData("""{"DecimalPlaces":"1","RoundingType":"Floor"}""", "-1.23", "-1.3")]
    [InlineData("""{"DecimalPlaces":1,"RoundingType":40}""", "1.23", "1.2")]
    [InlineData("""{"RoundingType":50}""", "2.5", "2")]
    [InlineData("""{"RoundingType":50}""", "-3.5", "-4")]
    public void サイト設定の端数処理を適用する(string definition, string input, string expected)
    {
        using var json = System.Text.Json.JsonDocument.Parse(definition);
        var settings = NumericColumnSettings.Read(json.RootElement);

        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture),
            settings.Round(decimal.Parse(input, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void 数値列ごとに固有の設定を読み取る()
    {
        var settings = ExtendedColumn.ReadSettings("""
            {
                "Columns": [
                    {"columnName":"NumA","decimalPlaces":2,"roundingType":20},
                    {"ColumnName":"Num001","DecimalPlaces":1,"RoundingType":40},
                    {"ColumnName":"ClassA","DecimalPlaces":4}
                ]
            }
            """);

        Assert.Equal(1.24m, settings.NumericSettings["NumA"].Round(1.235m));
        Assert.Equal(1.2m, settings.NumericSettings["Num001"].Round(1.235m));
        Assert.False(settings.NumericSettings.ContainsKey("ClassA"));
    }
}
