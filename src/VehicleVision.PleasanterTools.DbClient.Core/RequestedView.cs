using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed record RequestedView(JsonElement Definition)
{
    public static RequestedView Parse(string viewJson)
    {
        ArgumentNullException.ThrowIfNull(viewJson);
        using var json = JsonDocument.Parse(viewJson);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("View JSON にはオブジェクトを指定してください。");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in json.RootElement.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                throw new JsonException("View JSON に重複するプロパティがあります。");
            }
            switch (property.Name.ToLowerInvariant())
            {
                case "columnfilterhash":
                    RequireKind(property.Value, JsonValueKind.Object);
                    break;
                case "columnfiltersearchtypes":
                    RequireKind(property.Value, JsonValueKind.Object);
                    ValidateKeys(property.Value, value => SavedView.TryTextOperator(value, out _));
                    break;
                case "columnsorterhash":
                    RequireKind(property.Value, JsonValueKind.Object);
                    ValidateKeys(property.Value, value => value.ToString().ToLowerInvariant() is "asc" or "desc" or "0" or "1");
                    break;
                case "gridcolumns":
                case "columnfilternegatives":
                    RequireKind(property.Value, JsonValueKind.Array);
                    var columns = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var column in property.Value.EnumerateArray())
                    {
                        if (column.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(column.GetString())
                            || !columns.Add(column.GetString()!))
                        {
                            throw new JsonException("View JSON の列名は、重複しない文字列で指定してください。");
                        }
                    }
                    break;
                case "search":
                    RequireKind(property.Value, JsonValueKind.String);
                    break;
                case "incomplete":
                case "own":
                case "nearcompletiontime":
                case "delay":
                case "overdue":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw new JsonException("View JSON の簡易フィルタには真偽値を指定してください。");
                    }
                    break;
                default:
                    throw new NotSupportedException("View JSON に未対応のプロパティが含まれています。");
            }
        }
        return new(json.RootElement.Clone());
    }

    private static void RequireKind(JsonElement value, JsonValueKind kind)
    {
        if (value.ValueKind != kind)
        {
            throw new JsonException("View JSON のプロパティの型が正しくありません。");
        }
    }

    private static void ValidateKeys(JsonElement value, Func<JsonElement, bool> validValue)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in value.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(entry.Name) || !keys.Add(entry.Name) || !validValue(entry.Value))
            {
                throw new JsonException("View JSON の列設定が正しくありません。");
            }
        }
    }
}
