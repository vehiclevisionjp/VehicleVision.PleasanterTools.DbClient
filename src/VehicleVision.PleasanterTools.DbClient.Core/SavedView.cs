using System.Globalization;
using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed record SavedLink(bool Multiple, IReadOnlyList<long> SiteIds);

internal sealed record SavedView(PleasanterView Query, HashSet<string> Grid, ExtendedColumn[] Fields)
{
    public Func<LinkTitles, IEnumerable<PleasanterColumnFilter>>? LinkedFilters { get; init; }

    private static readonly string[] UnsupportedOptions =
    [
        "Incomplete", "Own", "NearCompletionTime", "Delay", "Overdue", "KeepFilterState",
        "KeepSorterState", "ColumnFilterNegatives", "ColumnFilterExpressions", "ViewExtensionsHash", "ShowHistory",
        "MergeSessionViewFilters", "MergeSessionViewSorters", "OnSelectingWhere", "OnSelectingOrderBy", "ColumnPlaceholders"
    ];

    public static SavedView? Load(
        string settings, PleasanterTable table, int viewId, int userId, int deptId, string groupsJson, string userZone,
        DateTimeOffset? now = null, int minimumTimeMilliseconds = 3)
    {
        using var json = JsonDocument.Parse(settings);
        var root = json.RootElement;
        var view = Array(Property(root, "Views"))
            .Where(item => Property(item, "Id") is { ValueKind: JsonValueKind.Number } id
                && id.TryGetInt32(out var candidate) && candidate == viewId)
            .SingleOrDefault();
        if (view.ValueKind == JsonValueKind.Undefined || !CanUse(view, userId, deptId, groupsJson))
        {
            return null;
        }

        if (UnsupportedOptions.Any(name => HasValue(Property(view, name))))
        {
            throw new NotSupportedException("保存済みビューに未対応の一覧条件が含まれています。");
        }

        var configuredColumns = Property(view, "GridColumns");
        if (configuredColumns.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            configuredColumns = Property(root, "GridColumns");
        }
        var grid = configuredColumns.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? DefaultGrid(table)
            : Array(configuredColumns).Select(item => item.GetString() ?? throw new JsonException("一覧項目名が空です。")).ToArray();
        var id = table == PleasanterTable.Issues ? "IssueId" : "ResultId";
        var projected = grid.ToHashSet(StringComparer.Ordinal);
        var links = ReadLinks(root);
        var savedFilters = Object(Property(view, "ColumnFilterHash")).Where(filter => HasValue(filter.Value)).ToArray();
        var sorts = Object(Property(view, "ColumnSorterHash")).Select(ReadSort).OfType<PleasanterSort>().ToArray();
        var joined = grid.Concat(savedFilters.Select(filter => filter.Name)).Concat(sorts.Select(sort => sort.Column))
            .Where(name => name.Contains(',')).Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, name => LinkedField.Parse(name, links), StringComparer.Ordinal);
        var fields = grid.Distinct(StringComparer.Ordinal)
            .Where(name => name != id && name is not ("Title" or "CreatedTime" or "UpdatedTime"))
            .Select(name => joined.TryGetValue(name, out var target) ? ExtendedColumn.FromJoined(target)
                : ExtendedColumn.ParseGridColumn(table, name, links.ContainsKey(name))).ToArray();
        ValidateGrid(root, projected, links);

        var searchTypes = Property(view, "ColumnFilterSearchTypes");
        var relativeDates = new RelativeDates(userZone, now ?? DateTimeOffset.UtcNow, minimumTimeMilliseconds);
        var filters = savedFilters
            .Where(filter => !joined.ContainsKey(filter.Name))
            .Select(filter => ReadFilter(root, table, filter, searchTypes, relativeDates, links))
            .OfType<PleasanterColumnFilter>()
            .ToArray();
        var pending = savedFilters.Where(filter => joined.ContainsKey(filter.Name)).Select(filter =>
            (Field: joined[filter.Name], Value: filter.Value.Clone(),
                SearchType: Property(searchTypes, filter.Name) is { ValueKind: not JsonValueKind.Undefined } mode ? mode.Clone() : default)).ToArray();
        return new(new()
        {
            Filters = filters, Sorts = sorts, Search = ReadSearch(root, view), LinkColumns = links, JoinedFields = joined
        }, projected, fields)
        {
            LinkedFilters = pending.Length == 0 ? null : titles => pending.Select(filter =>
            {
                using var target = JsonDocument.Parse(titles.Settings(filter.Field.SiteId));
                return ReadFilter(target.RootElement, table, filter.Field.Name, filter.Value, filter.SearchType,
                    relativeDates, link: null, filter.Field.Storage.Name, filter.Field.Storage.Kind);
            }).OfType<PleasanterColumnFilter>().ToArray()
        };
    }

    private static SavedSearch? ReadSearch(JsonElement site, JsonElement view)
    {
        var text = Property(view, "Search");
        if (!HasValue(text))
        {
            return null;
        }
        if (text.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("保存済みビューの検索キーワードは文字列で指定してください。");
        }
        var type = Property(site, "SearchType");
        var mode = type.ToString().ToLowerInvariant() switch
        {
            "10" or "fulltext" => SavedSearchMode.FullText,
            "" or "15" or "partialmatch" => SavedSearchMode.PartialMatch,
            "20" or "matchinfrontoftitle" => SavedSearchMode.TitlePrefix,
            "30" or "broadmatchoftitle" => SavedSearchMode.TitleContains,
            _ => throw new NotSupportedException("保存済みビューの検索方式に対応していません。")
        };
        return new(text.GetString()!, mode);
    }

    private static bool CanUse(JsonElement view, int userId, int deptId, string groupsJson)
    {
        var users = Array(Property(view, "Users")).Select(value => value.GetInt32()).ToArray();
        var depts = Array(Property(view, "Depts")).Select(value => value.GetInt32()).ToArray();
        var groups = Array(Property(view, "Groups")).Select(value => value.GetInt32()).ToArray();
        return (users.Length == 0 && depts.Length == 0 && groups.Length == 0)
            || users.Contains(userId)
            || (deptId > 0 && depts.Contains(deptId))
            || (groups.Length > 0 && (JsonSerializer.Deserialize<int[]>(groupsJson) ?? []).Intersect(groups).Any());
    }

    private static string[] DefaultGrid(PleasanterTable table) => table == PleasanterTable.Issues
        ? ["IssueId", "StartTime", "CompletionTime", "WorkValue", "ProgressRate", "RemainingWorkValue", "Status", "Manager", "Owner"]
        : ["ResultId", "Status", "Manager", "Owner"];

    internal static IReadOnlyDictionary<string, SavedLink> ReadLinks(JsonElement settings)
    {
        var links = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        foreach (var link in Array(Property(settings, "Links")))
        {
            if (Property(link, "ColumnName") is { ValueKind: JsonValueKind.String } name)
            {
                Add(name.GetString()!, SiteId(Property(link, "SiteId")));
            }
        }
        foreach (var column in Array(Property(settings, "Columns")))
        {
            if (Property(column, "ColumnName") is { ValueKind: JsonValueKind.String } name
                && Property(column, "ChoicesText") is { ValueKind: JsonValueKind.String } choices)
            {
                foreach (var site in LinkedChoices(choices.GetString()!))
                {
                    Add(name.GetString()!, site);
                }
            }
        }
        return links.ToDictionary(pair => pair.Key,
            pair => new SavedLink(Property(Column(settings, pair.Key), "MultipleSelections").ValueKind == JsonValueKind.True,
                pair.Value.Order().ToArray()), StringComparer.Ordinal);

        void Add(string name, long site)
        {
            if (site <= 0 || !name.StartsWith("Class", StringComparison.Ordinal))
            {
                return;
            }
            if (!links.TryGetValue(name, out var sites))
            {
                sites = [];
                links.Add(name, sites);
            }
            sites.Add(site);
        }
    }

    private static IEnumerable<long> LinkedChoices(string choices)
    {
        var text = choices.AsSpan().TrimStart();
        if (text.IsEmpty)
        {
            return [];
        }
        if (text[0] == '[' && text[1..].TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var json = JsonDocument.Parse(choices);
                return Array(json.RootElement).Select(link => SiteId(Property(link, "SiteId"))).ToArray();
            }
            catch (JsonException)
            {
                return [];
            }
        }
        return choices.Split('\n', StringSplitOptions.TrimEntries)
            .Where(line => line.Length >= 5 && line.StartsWith("[[", StringComparison.Ordinal) && line.EndsWith("]]", StringComparison.Ordinal))
            .Select(line => long.TryParse(line[2..^2].Split(',', 2)[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                ? id : 0);
    }

    private static long SiteId(JsonElement value) => value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var id) ? id : 0;

    private static void ValidateGrid(JsonElement settings, HashSet<string> grid, IReadOnlyDictionary<string, SavedLink> links)
    {
        if (Array(Property(settings, "Columns")).Any(column => Property(column, "ColumnName") is { ValueKind: JsonValueKind.String } name
                && grid.Contains(name.GetString()!) && !links.ContainsKey(name.GetString()!)
                && Property(column, "MultipleSelections").ValueKind == JsonValueKind.True))
        {
            throw new NotSupportedException("リンク以外の複数選択項目を含む保存済みビューには対応していません。");
        }
    }

    private static PleasanterSort? ReadSort(JsonProperty sort) => sort.Value.ToString().ToLowerInvariant() switch
    {
        "asc" or "0" => new(sort.Name),
        "desc" or "1" => new(sort.Name, Descending: true),
        "release" or "2" => null,
        _ => throw new NotSupportedException("保存済みビューの並び順を解釈できません。")
    };

    private static PleasanterColumnFilter? ReadFilter(
        JsonElement settings, PleasanterTable table, JsonProperty filter, JsonElement searchTypes, RelativeDates relativeDates,
        IReadOnlyDictionary<string, SavedLink> links)
        => ReadFilter(settings, table, filter.Name, filter.Value, Property(searchTypes, filter.Name), relativeDates,
            links.GetValueOrDefault(filter.Name), filter.Name);

    private static PleasanterColumnFilter? ReadFilter(JsonElement settings, PleasanterTable table, string name, JsonElement storedValue,
        JsonElement searchType, RelativeDates relativeDates, SavedLink? link, string storageName, string? storageKind = null)
    {
        var kind = storageKind ?? ViewQuery.StandardKind(table, name) ?? ExtendedColumn.Parse(name).Kind;
        var text = kind is "Text" or "Class" or "Description";
        var isLink = link is not null;
        var multipleLink = link?.Multiple == true;
        var (textOperator, multiple) = text
            ? TextMode(settings, searchType, storageName, isLink, multipleLink)
            : (PleasanterFilterOperator.Equal, kind != "Check");
        using var list = multiple && storedValue.ValueKind == JsonValueKind.String && storedValue.GetString()!.TrimStart().StartsWith('[')
            ? JsonDocument.Parse(storedValue.GetString()!)
            : null;
        var source = list?.RootElement ?? storedValue;
        var values = multiple && source.ValueKind == JsonValueKind.Array ? Array(source).Select(ValueText) : [ValueText(source)];
        var shiftCompletionDate = storageName == "CompletionTime"
            && Property(Column(settings, storageName), "EditorFormat").ToString() is not ("Ymdhm" or "Ymdhms");
        var conditions = isLink
            ? ReadLinkConditions(values.ToArray(), textOperator, multipleLink)
            : values.Select(value => ReadCondition(kind, value, textOperator, relativeDates, shiftCompletionDate)).ToArray();
        if (conditions.Length == 0)
        {
            if (isLink)
            {
                return null;
            }
            throw new NotSupportedException("保存済みビューに空の列条件が含まれています。");
        }
        return new(name, conditions);
    }

    private static (PleasanterFilterOperator Operator, bool Multiple) TextMode(
        JsonElement settings, JsonElement searchType, string name, bool isLink, bool multipleLink)
    {
        var column = Column(settings, name);
        var hasChoices = isLink || HasValue(Property(column, "ChoicesText"));
        var mode = searchType;
        if (mode.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            mode = Property(column, "SearchType");
        }
        if (mode.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return hasChoices && !multipleLink
                ? (PleasanterFilterOperator.Equal, true)
                : (PleasanterFilterOperator.Contains, multipleLink);
        }
        return mode.ToString().ToLowerInvariant() switch
        {
            "1" or "partialmatch" => (PleasanterFilterOperator.Contains, hasChoices),
            "2" or "exactmatch" => (PleasanterFilterOperator.Equal, hasChoices),
            "3" or "forwardmatch" => (PleasanterFilterOperator.StartsWith, hasChoices),
            "11" or "partialmatchmultiple" => (PleasanterFilterOperator.Contains, true),
            "12" or "exactmatchmultiple" => (PleasanterFilterOperator.Equal, true),
            "13" or "forwardmatchmultiple" => (PleasanterFilterOperator.StartsWith, true),
            _ => throw new NotSupportedException("保存済みビューの文字列検索タイプを解釈できません。")
        };
    }

    private static PleasanterFilterValue[] ReadLinkConditions(
        string[] values, PleasanterFilterOperator mode, bool multiple)
    {
        var blank = new PleasanterFilterValue(PleasanterFilterOperator.Equal, "\t")
        {
            LinkBlank = multiple ? LinkBlankMatch.EmptySelection : LinkBlankMatch.EmptyString
        };
        if (!multiple || mode == PleasanterFilterOperator.Contains)
        {
            return values.Select(value => value == "\t" ? blank
                : new(mode, multiple ? JsonSerializer.Serialize(value) : value)).ToArray();
        }
        if (values.Length == 1 && values[0] == "\t" || values.Length == 0 && mode == PleasanterFilterOperator.Equal)
        {
            return [blank];
        }
        var stored = JsonSerializer.Serialize(values);
        return mode == PleasanterFilterOperator.StartsWith
            ? [new(mode, stored[..^1]), blank with { LinkBlank = LinkBlankMatch.EmptyString }]
            : [new(mode, stored)];
    }

    private static JsonElement Column(JsonElement settings, string name) => Array(Property(settings, "Columns"))
        .FirstOrDefault(item => Property(item, "ColumnName") is { ValueKind: JsonValueKind.String } columnName
            && columnName.ValueEquals(name));

    private static PleasanterFilterValue ReadCondition(
        string kind, string value, PleasanterFilterOperator textOperator, RelativeDates relativeDates, bool shiftCompletionDate)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new NotSupportedException("空欄に一致する保存済みフィルタには対応していません。");
        }
        if (kind is "Text" or "Class" or "Description")
        {
            return new(textOperator, value);
        }
        if (kind == "Check")
        {
            return new(PleasanterFilterOperator.Equal, value.ToLowerInvariant() switch
            {
                "1" or "true" => true,
                "2" or "false" => false,
                _ => throw new NotSupportedException("保存済みビューのチェック項目の条件を解釈できません。")
            });
        }

        var bounds = value.Split(',', 2, StringSplitOptions.TrimEntries);
        if (kind == "Date" && relativeDates.Resolve(bounds[0], shiftCompletionDate) is { } relative)
        {
            return relative;
        }
        var userZone = relativeDates.ZoneId;
        if (bounds.Length == 1)
        {
            return new(kind == "Date" ? PleasanterFilterOperator.AtLeast : PleasanterFilterOperator.Equal,
                FilterValue(kind, bounds[0], userZone));
        }
        if (bounds[0].Length == 0)
        {
            return new(PleasanterFilterOperator.AtMost, FilterValue(kind, bounds[1], userZone));
        }
        var lower = FilterValue(kind, bounds[0], userZone);
        return bounds[1].Length == 0
            ? new(PleasanterFilterOperator.AtLeast, lower)
            : new(PleasanterFilterOperator.Between, lower, FilterValue(kind, bounds[1], userZone));
    }

    private static object FilterValue(string kind, string value, string userZone) => kind switch
    {
        "Id" when long.TryParse(value, CultureInfo.InvariantCulture, out var id) => id,
        "Int" when int.TryParse(value, CultureInfo.InvariantCulture, out var number) => number,
        "Num" when decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var number) => number,
        "Date" => LocalDate(value, userZone),
        _ => throw new NotSupportedException("保存済みビューの日付または数値の条件を解釈できません。")
    };

    private static DateTimeOffset LocalDate(string value, string userZone)
    {
        string[] formats = ["yyyy/M/d", "yyyy/M/d H:m", "yyyy/M/d H:m:s.FFFFFFF", "yyyy-M-d", "yyyy-M-d H:m",
            "yyyy-M-d H:m:s.FFFFFFF", "yyyy-M-d'T'H:m:s.FFFFFFF"];
        if (string.IsNullOrWhiteSpace(userZone)
            || !DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new NotSupportedException("保存済みビューの日付条件には固定日時と利用者のタイムゾーンが必要です。");
        }
        var zone = TimeZoneInfo.FindSystemTimeZoneById(userZone.Trim());
        if (zone.IsInvalidTime(date) || zone.IsAmbiguousTime(date))
        {
            throw new NotSupportedException("保存済みビューの日付条件を一つの時刻に特定できません。");
        }
        return new(date, zone.GetUtcOffset(date));
    }

    private static string ValueText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => value.ToString(),
        _ => throw new NotSupportedException("保存済みビューの列条件を解釈できません。")
    };

    private static bool HasValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.String => value.GetString()!.Length > 0,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        _ => true
    };

    private static JsonElement Property(JsonElement parent, string name)
    {
        if (parent.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return default;
        }
        return parent.EnumerateObject().Where(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .SingleOrDefault().Value;
    }

    private static IEnumerable<JsonElement> Array(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? [] : value.EnumerateArray();

    private static IEnumerable<JsonProperty> Object(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? [] : value.EnumerateObject();

    private readonly record struct RelativeDates(string ZoneId, DateTimeOffset Now, int MinimumTimeMilliseconds)
    {
        public PleasanterFilterValue? Resolve(string value, bool shiftCompletionDate)
        {
            if (value is not ("Today" or "ThisMonth" or "ThisYear"))
            {
                return null;
            }
            if (string.IsNullOrWhiteSpace(ZoneId))
            {
                throw new NotSupportedException("相対日付のフィルタには利用者のタイムゾーンが必要です。");
            }

            var zone = TimeZoneInfo.FindSystemTimeZoneById(ZoneId.Trim());
            var day = TimeZoneInfo.ConvertTime(Now, zone).Date;
            var (first, next) = value switch
            {
                "Today" => (day, day.AddDays(1)),
                "ThisMonth" => Month(day),
                _ => (new DateTime(day.Year, 1, 1), new DateTime(day.Year + 1, 1, 1))
            };
            if (shiftCompletionDate)
            {
                // 日付だけを入力する完了日時列は、保存時刻を翌日の境界で比較する。
                first = first.AddDays(1);
                next = next.AddDays(1);
            }
            var last = next.AddMilliseconds(-MinimumTimeMilliseconds);
            // 標準 API は期間末の補正後に、比較条件を秒単位の日時に変換する。
            last = last.AddTicks(-(last.Ticks % TimeSpan.TicksPerSecond));
            return new(PleasanterFilterOperator.Between, ToInstant(first, zone), ToInstant(last, zone));
        }

        private static (DateTime First, DateTime Next) Month(DateTime day)
        {
            var first = new DateTime(day.Year, day.Month, 1);
            return (first, first.AddMonths(1));
        }

        private static DateTimeOffset ToInstant(DateTime wallTime, TimeZoneInfo zone)
        {
            // 日の境界が夏時間で欠ける場合も、Pleasanter の既定オフセットで評価する。
            return zone.IsInvalidTime(wallTime)
                ? new DateTimeOffset(wallTime, zone.BaseUtcOffset)
                : new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(wallTime, zone));
        }
    }
}
