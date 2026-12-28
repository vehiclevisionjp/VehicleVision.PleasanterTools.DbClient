using System.Text.Json;
using System.Text.Json.Serialization;

namespace VehicleVision.PleasanterTools.DbClient;

[JsonConverter(typeof(JsonStringEnumConverter<NumericRounding>))]
internal enum NumericRounding
{
    AwayFromZero = 10,
    Ceiling = 20,
    Truncate = 30,
    Floor = 40,
    ToEven = 50
}

internal readonly record struct NumericColumnSettings(int? DecimalPlaces, NumericRounding? RoundingType)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public static NumericColumnSettings Read(JsonElement definition) =>
        definition.Deserialize<NumericColumnSettings>(JsonOptions);

    public decimal Round(decimal value)
    {
        var mode = RoundingType ?? NumericRounding.AwayFromZero;
        var precision = DecimalPlaces.GetValueOrDefault();
        return mode switch
        {
            NumericRounding.AwayFromZero => decimal.Round(value, precision, MidpointRounding.AwayFromZero),
            NumericRounding.Ceiling => decimal.Round(value, precision, MidpointRounding.ToPositiveInfinity),
            NumericRounding.Truncate => decimal.Round(value, precision, MidpointRounding.ToZero),
            NumericRounding.Floor => decimal.Round(value, precision, MidpointRounding.ToNegativeInfinity),
            NumericRounding.ToEven => decimal.Round(value, precision, MidpointRounding.ToEven),
            _ => value
        };
    }
}
