using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed partial class ExtendedColumn
{
    private static readonly JsonSerializerOptions AttachmentJson = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string kind;
    private readonly bool link;

    private ExtendedColumn(string name, string kind, bool link = false, LinkedField? joined = null)
    {
        Name = name;
        this.kind = kind;
        this.link = link;
        Joined = joined;
    }

    public string Name { get; }
    public LinkedField? Joined { get; }
    internal string Kind => kind;

    public static ExtendedColumn Parse(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var match = ColumnName().Match(name);
        return match.Success
            ? new(name, match.Groups[1].Value)
            : throw new ArgumentException($"追加項目として指定できない列です: {name}", nameof(name));
    }

    internal static bool IsAttachment(string name) => AttachmentName().IsMatch(name);

    internal static ExtendedColumn FromAttachment(string name) => new(name, "Attachments");

    internal static bool ContainsCurrentAttachment(string json, Guid guid)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var attachments = JsonSerializer.Deserialize<AttachmentMetadata?[]>(json, AttachmentJson);
            return attachments?.Any(item => item is { Deleted: not true }
                && Guid.TryParseExact(item.Guid, "N", out var id) && id == guid) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static ExtendedColumn FromJoined(LinkedField field) => new(field.Name, field.Storage.Kind, joined: field);

    internal static ExtendedColumn ParseGridColumn(PleasanterTable table, string name, bool link = false)
    {
        if (IsAttachment(name))
        {
            return FromAttachment(name);
        }
        if (name == "RemainingWorkValue" && table == PleasanterTable.Issues)
        {
            return new(name, "Num");
        }
        var column = ViewQuery.StandardKind(table, name) is { } kind ? new(name, kind) : Parse(name);
        return link && column.Kind == "Class" ? new(name, "Class", link: true) : column;
    }

    internal string SqlProjection => Name == "RemainingWorkValue"
        ? "r.\"WorkValue\" * (1 - r.\"ProgressRate\" / 100.0) AS \"RemainingWorkValue\""
        : $"r.\"{Name}\"";

    internal IEnumerable<ExtendedColumn> StorageColumns() => Joined is { } joined ? [joined.Source]
        : Name == "RemainingWorkValue" ? [new("WorkValue", "Num"), new("ProgressRate", "Num")] : [this];

    [GeneratedRegex(@"\A(Class|Num|Date|Description|Check)(?:[A-Z]|(?!000)[0-9]{3}|[1-9][0-9]{3})\z")]
    private static partial Regex ColumnName();

    [GeneratedRegex(@"\AAttachments(?:[A-Z]|(?!000)[0-9]{3}|[1-9][0-9]{3})\z")]
    private static partial Regex AttachmentName();

    public bool MatchesType(string dataType) => kind switch
    {
        "Class" or "Description" or "Text" or "Attachments" => dataType is "character varying" or "character" or "text"
            or "varchar" or "nvarchar" or "char" or "nchar" or "ntext" or "tinytext" or "mediumtext" or "longtext",
        "Num" => dataType is "numeric" or "decimal" or "money" or "smallmoney",
        "Date" => dataType is "timestamp without time zone" or "datetime" or "datetime2" or "smalldatetime",
        "Check" => dataType is "boolean" or "bit" or "tinyint",
        "Int" => dataType is "integer" or "int" or "smallint",
        "Id" => dataType == "bigint",
        _ => false
    };

    internal sealed record SiteColumns(HashSet<string> Enabled, Dictionary<string, NumericColumnSettings> NumericSettings);

    public static SiteColumns ReadSettings(string siteSettings)
    {
        using var json = JsonDocument.Parse(siteSettings);
        return ReadSettings(json.RootElement);
    }

    internal static SiteColumns ReadSettings(JsonElement siteSettings)
    {
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        var numericSettings = new Dictionary<string, NumericColumnSettings>(StringComparer.Ordinal);
        foreach (var property in siteSettings.EnumerateObject())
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
            else if (property.Name.Equals("Columns", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var definition in property.Value.EnumerateArray())
                {
                    if (definition.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = definition.EnumerateObject()
                        .FirstOrDefault(field => field.Name.Equals("ColumnName", StringComparison.OrdinalIgnoreCase)).Value;
                    if (name.ValueKind == JsonValueKind.String && name.GetString() is { } column
                        && ColumnName().Match(column).Groups[1].Value == "Num" && !numericSettings.ContainsKey(column))
                    {
                        numericSettings.Add(column, NumericColumnSettings.Read(definition));
                    }
                }
            }
        }

        return new(enabled, numericSettings);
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
        DbDataReader reader, IReadOnlyList<ExtendedColumn> fields, SiteColumns settings, RecordTimeConverter times,
        ColumnReadAccess access, RecordUser recordUsers, int firstOrdinal, bool savedGrid = false, LinkTitles? linkTitles = null,
        RecordUser? currentRecordUsers = null)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if ((savedGrid || settings.Enabled.Contains(field.Name)) && Visible(field.Name)
                && (field.Name != "RemainingWorkValue"
                    || (Visible("WorkValue") && Visible("ProgressRate"))))
            {
                var ordinal = index + firstOrdinal;
                if (field.Joined is not null)
                {
                    if (linkTitles?.ProjectsMultiple(field.Name) == true)
                    {
                        var items = reader.IsDBNull(ordinal) ? [] : field.ReadJoinedValues(reader.GetString(ordinal), times);
                        if (items.Length > 0)
                        {
                            values.Add(field.Name, Array.AsReadOnly(items));
                        }
                    }
                    else if (linkTitles is not null && Convert.ToInt32(reader.GetValue(reader.GetOrdinal(linkTitles.VisibilityAlias(field.Name)))) != 0)
                    {
                        values.Add(field.Name, field.GetValue(reader, ordinal, times, settings, savedGrid));
                    }
                    continue;
                }
                if (linkTitles?.Displays(field.Name) == true)
                {
                    values.Add(field.Name, linkTitles.DisplaysMultiple(field.Name)
                        ? reader.IsDBNull(ordinal) ? "" : LinkTitles.ReadMultiple(reader.GetString(ordinal))
                        : reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal));
                }
                else
                {
                    values.Add(field.Name, field.GetValue(reader, ordinal, times, settings, savedGrid));
                }
            }
        }

        return new ReadOnlyDictionary<string, object?>(values);

        bool Visible(string name) => access.Allows(name, recordUsers, currentRecordUsers);
    }

    private object?[] ReadJoinedValues(string json, RecordTimeConverter times)
    {
        var items = JsonSerializer.Deserialize<JoinedValue[]>(json) ?? [];
        return items.OrderBy(item => item.Position, StringComparer.Ordinal).Select<JoinedValue, object?>(item =>
        {
            var value = item.Value;
            if (value.ValueKind == JsonValueKind.Null)
            {
                return kind is "Class" or "Description" or "Text" ? "" : null;
            }
            return kind switch
            {
                "Date" => times.Convert(DateTime.Parse(value.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                "Num" => value.GetDecimal(),
                "Check" => value.GetInt32() != 0,
                "Attachments" => ReadAttachmentMetadata(value.GetString()!),
                "Int" => value.GetInt32(),
                "Id" => value.GetInt64(),
                _ => value.GetString()
            };
        }).ToArray();
    }

    private object? GetValue(DbDataReader reader, int ordinal, RecordTimeConverter times, SiteColumns settings, bool savedGrid)
    {
        if (reader.IsDBNull(ordinal))
        {
            return link || (Joined is not null && kind is "Class" or "Description" or "Text") ? "" : null;
        }

        return kind switch
        {
            "Date" => times.Convert(reader.GetDateTime(ordinal)),
            "Num" when savedGrid => reader.GetDecimal(ordinal),
            "Num" => settings.NumericSettings.GetValueOrDefault(Name).Round(reader.GetDecimal(ordinal)),
            "Check" => Convert.ToBoolean(reader.GetValue(ordinal)),
            "Attachments" => ReadAttachmentMetadata(reader.GetString(ordinal)),
            "Int" => Convert.ToInt32(reader.GetValue(ordinal)),
            "Id" => reader.GetInt64(ordinal),
            _ => reader.GetString(ordinal)
        };
    }

    private static string? ReadAttachmentMetadata(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        var attachments = JsonSerializer.Deserialize<AttachmentMetadata[]>(json, AttachmentJson) ?? [];
        var active = attachments.Where(file => file.Deleted != true)
            .Select(file => new { file.Guid, file.Name, file.Size, file.HashCode }).ToArray();
        return active.Length == 0 ? null : JsonSerializer.Serialize(active, AttachmentJson);
    }

    private sealed record AttachmentMetadata(string? Guid, string? Name, long? Size, string? HashCode, bool? Deleted);
    private sealed record JoinedValue(string Position, JsonElement Value);
}
