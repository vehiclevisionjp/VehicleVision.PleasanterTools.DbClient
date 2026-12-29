using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed partial class ReadResponseShape
{
    private static readonly DateTime EmptyDate = new(1899, 12, 30);
    private static readonly string[] ItemGroups = ["ClassHash", "NumHash", "DateHash", "DescriptionHash", "CheckHash", "AttachmentsHash"];
    private readonly PleasanterResponseOptions options;
    private readonly string[]? columns;
    private readonly IReadOnlyDictionary<string, ColumnDisplay> definitions;
    private readonly Dictionary<string, PleasanterColumnDisplay> overrides;
    private readonly List<Dictionary<string, DisplayField>> rows = [];
    private readonly HashSet<int> userIds = [];

    public ReadResponseShape(PleasanterResponseOptions options, IReadOnlyCollection<string> columns, string settings)
    {
        this.options = options;
        this.columns = columns.Count == 0 ? null : columns.Distinct(StringComparer.Ordinal).ToArray();
        using var json = JsonDocument.Parse(settings);
        var definitionsByName = new Dictionary<string, ColumnDisplay>(StringComparer.Ordinal);
        var storedColumns = Property(json.RootElement, "Columns");
        if (storedColumns.ValueKind == JsonValueKind.Array)
        {
            foreach (var definition in storedColumns.EnumerateArray())
            {
                if (Text(definition, "ColumnName") is { Length: > 0 } name)
                {
                    definitionsByName.TryAdd(name, ColumnDisplay.Read(definition));
                }
            }
        }
        definitions = definitionsByName;
        overrides = new(options.ColumnOverrides ?? new Dictionary<string, PleasanterColumnDisplay>(), StringComparer.Ordinal);
    }

    public IEnumerable<int> UserIds => userIds;

    public void Capture(DbDataReader reader, PleasanterRecord record, string idColumn,
        IReadOnlyList<ExtendedColumn> fields, Func<string, bool> visible)
    {
        var values = new Dictionary<string, DisplayField>(StringComparer.Ordinal);
        Add(idColumn, "Id", record.Id);
        Add("Title", "Text", record.Title);
        Add("CreatedTime", "Date", record.CreatedTime);
        Add("UpdatedTime", "Date", record.UpdatedTime);
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if (options.Format == PleasanterResponseFormat.Item && field.Joined is not null)
            {
                continue;
            }
            if (record.Fields.TryGetValue(field.Name, out var value))
            {
                // 既存の Fields が丸め済みでも、閲覧可能な列だけは API の Value に保存値を使う。
                var raw = field.Kind == "Num" && field.Joined is null && value is not null
                    ? reader.GetDecimal(11 + index)
                    : value;
                values.TryAdd(field.Name, new(field.Kind, raw, field.Joined is null));
            }
        }
        if (options.Format == PleasanterResponseFormat.KeyValues)
        {
            foreach (var name in columns ?? values.Keys.AsEnumerable())
            {
                if (IsUser(name) && ValueDisplay(name) != PleasanterValueDisplay.Value
                    && values.GetValueOrDefault(name).Value is int id && id > 0)
                {
                    userIds.Add(id);
                }
            }
        }
        rows.Add(values);

        void Add(string name, string kind, object? value)
        {
            if (visible(name))
            {
                values.Add(name, new(kind, value, false));
            }
        }
    }

    public void Apply(List<PleasanterRecord> records, IReadOnlyDictionary<int, string> users)
    {
        for (var index = 0; index < records.Count; index++)
        {
            var values = rows[index];
            var output = new Dictionary<string, object?>(StringComparer.Ordinal);
            var item = options.Format == PleasanterResponseFormat.Item;
            var groups = item ? ItemGroups.ToDictionary(name => name, _ => new Dictionary<string, object?>(), StringComparer.Ordinal) : null;
            foreach (var name in columns ?? values.Keys.AsEnumerable())
            {
                if (!values.TryGetValue(name, out var field))
                {
                    continue;
                }
                var column = definitions.GetValueOrDefault(name, ColumnDisplay.Default);
                if (groups is not null)
                {
                    var target = field.Extension && groups.TryGetValue(field.Kind + "Hash", out var group) && IsExtension(name, field.Kind)
                        ? group
                        : output;
                    target.TryAdd(name, FormatItem(field, column));
                }
                else
                {
                    var key = (overrides.GetValueOrDefault(name)?.Key ?? options.KeyDisplay) == PleasanterKeyDisplay.LabelText
                        ? column.Label ?? name : name;
                    output.TryAdd(key, FormatValue(name, field, column, users));
                }
            }
            if (groups is not null)
            {
                foreach (var (name, group) in groups)
                {
                    output.Add(name, new ReadOnlyDictionary<string, object?>(group));
                }
            }
            records[index] = records[index] with { ApiData = new ReadOnlyDictionary<string, object?>(output) };
        }
    }

    private static bool IsExtension(string name, string kind) => name.StartsWith(kind, StringComparison.Ordinal)
        && name.Length > kind.Length && (name[kind.Length] is >= 'A' and <= 'Z' || char.IsAsciiDigit(name[kind.Length]));

    private static object? FormatItem(DisplayField field, ColumnDisplay column) => field.Kind switch
    {
        "Num" => field.Value is decimal value ? column.Rounding.Round(value) : column.NullableNumber ? null : 0m,
        "Date" => field.Value is DateTimeOffset date ? date.DateTime : EmptyDate,
        "Class" or "Text" or "Description" => field.Value ?? "",
        "Check" => field.Value ?? false,
        "Attachments" when field.Value is string metadata => JsonSerializer.Deserialize<JsonElement>(metadata),
        _ => field.Value
    };

    private PleasanterValueDisplay ValueDisplay(string name) => overrides.GetValueOrDefault(name)?.Value ?? options.ValueDisplay;

    private object? FormatValue(string name, DisplayField field, ColumnDisplay column, IReadOnlyDictionary<int, string> users)
    {
        var display = ValueDisplay(name);
        if (field.Value is IReadOnlyList<object?>)
        {
            return field.Value;
        }
        if (field.Kind == "Date")
        {
            return FormatDate(name, field.Value as DateTimeOffset?, column, display);
        }
        if (IsUser(name) && display != PleasanterValueDisplay.Value)
        {
            if (field.Value is not int id || !users.TryGetValue(id, out var userName))
            {
                return options.Culture.TwoLetterISOLanguageName == "ja" ? "(未設定)" : "(Not set)";
            }
            return userName.Length > 0 || display == PleasanterValueDisplay.Text ? userName : null;
        }
        if (column.Choices.Count > 0 && display != PleasanterValueDisplay.Value && (field.Kind == "Class" || name == "Status"))
        {
            return FormatChoice(field.Value, column);
        }
        if (display == PleasanterValueDisplay.Text)
        {
            return field.Kind == "Num" ? FormatNumber(field.Value as decimal?, column)
                : Convert.ToString(field.Kind == "Check" ? field.Value ?? false : field.Value, options.Culture) ?? "";
        }
        return field.Kind switch
        {
            "Class" or "Text" or "Description" => field.Value ?? "",
            "Check" => field.Value ?? false,
            _ => field.Value
        };
    }

    private static bool IsUser(string name) => name is "Manager" or "Owner" or "Creator" or "Updator";

    private static string? FormatChoice(object? value, ColumnDisplay column)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (column.Multiple && text.StartsWith('['))
        {
            try
            {
                var selections = JsonSerializer.Deserialize<string?[]>(text) ?? [];
                return string.Join(", ", selections.Select(choice => choice is null ? "" : column.Choices.GetValueOrDefault(choice, choice)));
            }
            catch (JsonException)
            {
                return text;
            }
        }
        if (text.Length == 0)
        {
            return column.Multiple ? "" : null;
        }
        return column.Choices.GetValueOrDefault(text, column.Multiple ? text : "? " + text);
    }

    private string FormatNumber(decimal? value, ColumnDisplay column)
    {
        if (value is null && column.NullableNumber)
        {
            return "";
        }
        var precision = Math.Clamp(column.Rounding.DecimalPlaces.GetValueOrDefault(), 0, 28);
        var number = value.GetValueOrDefault();
        var format = column.NumberFormat;
        if (string.IsNullOrEmpty(format))
        {
            format = precision == 0 ? "0" : "0." + new string('#', precision);
        }
        else if (format is "N" or "C")
        {
            format += precision.ToString(CultureInfo.InvariantCulture);
        }
        try
        {
            return number.ToString(format, options.Culture) + column.Unit;
        }
        catch (FormatException)
        {
            return number.ToString(options.Culture) + column.Unit;
        }
    }

    private object FormatDate(string name, DateTimeOffset? timestamp, ColumnDisplay column, PleasanterValueDisplay display)
    {
        var audit = name is "CreatedTime" or "UpdatedTime";
        if (display == PleasanterValueDisplay.Value)
        {
            return timestamp is { } value
                ? audit ? DateTime.SpecifyKind(value.UtcDateTime, DateTimeKind.Unspecified) : value.DateTime
                : EmptyDate;
        }
        if (timestamp is not { } date)
        {
            return "";
        }
        if (audit && display == PleasanterValueDisplay.DisplayValue)
        {
            return date.DateTime;
        }
        var dateFormat = options.Culture.TwoLetterISOLanguageName switch
        {
            "iv" or "en" => "MM/dd/yyyy",
            "ja" or "zh" or "es" or "vi" => "yyyy/MM/dd",
            "de" => "yyyy.MM.dd",
            "ko" => "yyyy.MM.dd.",
            _ => options.Culture.DateTimeFormat.ShortDatePattern
        };
        var format = audit ? $"ddd, {dateFormat} HH:mm:ss" : column.EditorFormat switch
        {
            "Ymdhm" => dateFormat + " HH:mm",
            "Ymdhms" => dateFormat + " HH:mm:ss",
            _ => dateFormat
        };
        return date.DateTime.ToString(format, options.Culture);
    }

    private static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object
        ? element.EnumerateObject().FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value
        : default;

    private static string? Text(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } text
        ? text.GetString() : null;

    private readonly record struct DisplayField(string Kind, object? Value, bool Extension);

    private sealed record ColumnDisplay(string? Label, Dictionary<string, string> Choices, bool Multiple,
        NumericColumnSettings Rounding, bool NullableNumber, string? NumberFormat, string? Unit, string? EditorFormat)
    {
        public static readonly ColumnDisplay Default = new(null, [], false, default, false, null, null, null);

        public static ColumnDisplay Read(JsonElement column)
        {
            var choices = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in (Text(column, "ChoicesText") ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.StartsWith("[[", StringComparison.Ordinal))
                {
                    var tokens = ChoiceSeparator().Split(line, 3);
                    var key = tokens[0].Replace("\\,", ",", StringComparison.Ordinal);
                    var label = tokens.Length > 1 && tokens[1].Length > 0
                        ? tokens[1].Replace("\\,", ",", StringComparison.Ordinal) : key;
                    choices.TryAdd(key, label);
                }
            }
            var labelText = Text(column, "LabelText");
            return new(string.IsNullOrEmpty(labelText) ? null : labelText, choices,
                Property(column, "MultipleSelections").ValueKind == JsonValueKind.True, NumericColumnSettings.Read(column),
                Property(column, "Nullable").ValueKind == JsonValueKind.True, Text(column, "Format"),
                Text(column, "Unit"), Text(column, "EditorFormat"));
        }
    }

    [GeneratedRegex(@"(?<!\\),")]
    private static partial Regex ChoiceSeparator();
}
