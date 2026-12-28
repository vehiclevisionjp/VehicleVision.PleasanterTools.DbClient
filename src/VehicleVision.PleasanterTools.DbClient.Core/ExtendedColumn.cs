using System.Collections.ObjectModel;
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed partial class ExtendedColumn
{
    private readonly string kind;

    private ExtendedColumn(string name, string kind)
    {
        Name = name;
        this.kind = kind;
    }

    public string Name { get; }

    public static ExtendedColumn Parse(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var match = ColumnName().Match(name);
        return match.Success
            ? new(name, match.Groups[1].Value)
            : throw new ArgumentException($"追加項目として指定できない列です: {name}", nameof(name));
    }

    [GeneratedRegex(@"\A(Class|Num|Date|Description|Check)(?:[A-Z]|(?!000)[0-9]{3}|[1-9][0-9]{3})\z")]
    private static partial Regex ColumnName();

    public bool MatchesType(string dataType) => kind switch
    {
        "Class" or "Description" => dataType is "character varying" or "character" or "text"
            or "varchar" or "nvarchar" or "char" or "nchar" or "ntext" or "tinytext" or "mediumtext" or "longtext",
        "Num" => dataType is "numeric" or "decimal" or "money" or "smallmoney",
        "Date" => dataType is "timestamp without time zone" or "datetime" or "datetime2" or "smalldatetime",
        "Check" => dataType is "boolean" or "bit" or "tinyint",
        _ => false
    };

    public static HashSet<string> ReadEnabledNames(string siteSettings)
    {
        using var json = JsonDocument.Parse(siteSettings);
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in json.RootElement.EnumerateObject())
        {
            if (property.Name.Equals("EditorColumnHash", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var tab in property.Value.EnumerateObject())
                {
                    AddNames(tab.Value, enabled);
                }
            }
            else if (property.Name.Equals("EditorColumns", StringComparison.OrdinalIgnoreCase)
                || property.Name.Equals("GridColumns", StringComparison.OrdinalIgnoreCase))
            {
                AddNames(property.Value, enabled);
            }
        }

        return enabled;
    }

    private static void AddNames(JsonElement element, HashSet<string> enabled)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var name in element.EnumerateArray())
        {
            if (name.ValueKind == JsonValueKind.String)
            {
                enabled.Add(name.GetString()!);
            }
        }
    }

    public static IReadOnlyDictionary<string, object?> ReadFields(
        DbDataReader reader, IReadOnlyList<ExtendedColumn> fields, HashSet<string> enabled, RecordTimeConverter times,
        ColumnReadAccess access, RecordUser recordUsers, int firstOrdinal)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if (enabled.Contains(field.Name) && access.Allows(field.Name, recordUsers))
            {
                values.Add(field.Name, field.GetValue(reader, index + firstOrdinal, times));
            }
        }

        return new ReadOnlyDictionary<string, object?>(values);
    }

    private object? GetValue(DbDataReader reader, int ordinal, RecordTimeConverter times)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        return kind switch
        {
            "Date" => times.Convert(reader.GetDateTime(ordinal)),
            "Num" => reader.GetDecimal(ordinal),
            "Check" => Convert.ToBoolean(reader.GetValue(ordinal)),
            _ => reader.GetString(ordinal)
        };
    }
}
