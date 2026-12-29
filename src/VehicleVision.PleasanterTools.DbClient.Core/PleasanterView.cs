using System.Data;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient;

/// <summary>一覧の列条件と並び順。列条件はすべて適用し、ソートは指定順に適用する。</summary>
public sealed record PleasanterView
{
    public IReadOnlyList<PleasanterColumnFilter> Filters { get; init; } = [];
    public IReadOnlyList<PleasanterFilterGroup> FilterGroups { get; init; } = [];
    public IReadOnlyList<PleasanterSort> Sorts { get; init; } = [];
    internal SavedSearch? Search { get; init; }
    internal SavedQuickFilters? QuickFilters { get; init; }
    internal IReadOnlyDictionary<string, SavedLink>? LinkColumns { get; init; }
    internal IReadOnlyDictionary<string, LinkedField> JoinedFields { get; init; } = new Dictionary<string, LinkedField>();
}

/// <summary>同じ列に対し、いずれかの値条件に一致するレコードを取得する。</summary>
public sealed record PleasanterColumnFilter(string Column, IReadOnlyList<PleasanterFilterValue> AnyOf)
{
    public bool Negated { get; init; }
}

/// <summary>列条件と下位グループを AND または OR で結合する。</summary>
public sealed record PleasanterFilterGroup(bool MatchAny, IReadOnlyList<PleasanterColumnFilter> Filters)
{
    public IReadOnlyList<PleasanterFilterGroup> Groups { get; init; } = [];
}

public enum PleasanterFilterOperator { Equal, StartsWith, Contains, AtLeast, AtMost, Between, IsBlank, ContainsSelection }

internal enum LinkBlankMatch { None, EmptyString, EmptySelection }

/// <summary>Between の Value と UpperValue は範囲の両端を含む。</summary>
public sealed record PleasanterFilterValue(PleasanterFilterOperator Operator, object Value, object? UpperValue = null)
{
    public static PleasanterFilterValue Blank { get; } = new(PleasanterFilterOperator.IsBlank, "");

    /// <summary>複数選択項目の値と選択順がすべて一致する条件を作る。</summary>
    public static PleasanterFilterValue ExactSelections(params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return values.Length == 0 ? Blank with { SelectionArray = true }
            : new(PleasanterFilterOperator.Equal, ViewQuery.EncodeSelection(values)) { SelectionArray = true };
    }
    internal LinkBlankMatch LinkBlank { get; init; }
    internal bool SelectionArray { get; init; }
}

public sealed record PleasanterSort(string Column, bool Descending = false);

internal sealed class ViewQuery
{
    private readonly PleasanterDbms dbms;
    private readonly List<(string Kind, PleasanterFilterValue Condition)> conditions = [];
    private readonly PleasanterColumnFilter[] filters;
    private readonly PleasanterFilterGroup[] filterGroups;
    private readonly PleasanterSort[] sorts;
    private readonly Dictionary<string, string> kinds = new(StringComparer.Ordinal);
    private readonly HashSet<string> nullableNumbers = new(StringComparer.Ordinal);
    private readonly HashSet<string> multipleChoices = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions SelectionJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string id;
    private readonly SavedSearch? search;
    private readonly SavedQuickFilters? quickFilters;
    private readonly IReadOnlyDictionary<string, SavedLink>? linkColumns;
    private readonly IReadOnlyDictionary<string, LinkedField> joinedFields;
    private SavedSearch.SearchPlan? searchPlan;
    private AttachmentSearch? attachmentSearch;

    public IReadOnlyList<ExtendedColumn> ExtendedColumns { get; }
    public IReadOnlyList<ExtendedColumn> AttachmentColumns => attachmentSearch?.Columns ?? [];
    public LinkTitles? LinkTitles { get; private set; }
    public bool RequiresItems => searchPlan is { Values.Length: > 0 } || sorts.Any(sort => sort.Column == "Title");

    public ViewQuery(PleasanterDbms dbms, PleasanterTable table, PleasanterView view, LinkTitles? linkTitles = null)
    {
        this.dbms = dbms;
        search = view.Search;
        quickFilters = view.QuickFilters;
        linkColumns = view.LinkColumns;
        joinedFields = view.JoinedFields;
        LinkTitles = linkTitles;
        searchPlan = search?.Compile(dbms);
        id = table == PleasanterTable.Issues ? "IssueId" : "ResultId";
        filters = view.Filters.Select(filter => filter with { AnyOf = filter.AnyOf.ToArray() }).ToArray();
        filterGroups = view.FilterGroups.Select(group => Snapshot(group, 1)).ToArray();
        var allFilters = filters.Concat(filterGroups.SelectMany(Leaves)).ToArray();
        var requestedSorts = view.Sorts.ToArray();
        if (requestedSorts.Length > 16 || requestedSorts.Select(sort => sort.Column).Distinct().Count() != requestedSorts.Length
            || allFilters.Length > 32 || allFilters.Any(filter => filter.AnyOf.Count == 0) || allFilters.Sum(filter => filter.AnyOf.Count) > 128)
        {
            throw new ArgumentException("フィルタの数または並び順の指定が無効です。", nameof(view));
        }

        var extended = new List<ExtendedColumn>();
        foreach (var name in allFilters.Select(filter => filter.Column).Concat(requestedSorts.Select(sort => sort.Column)).Distinct())
        {
            if (joinedFields.TryGetValue(name, out var joinedField))
            {
                extended.Add(joinedField.Source);
            }
            var kind = joinedFields.GetValueOrDefault(name)?.Storage.Kind ?? StandardKind(table, name);
            if (kind is null)
            {
                var column = ExtendedColumn.Parse(name);
                extended.Add(column);
                kind = column.Kind;
            }
            kinds.Add(name, kind);
        }
        ExtendedColumns = extended.AsReadOnly();

        foreach (var filter in allFilters)
        {
            foreach (var condition in filter.AnyOf)
            {
                var kind = kinds[filter.Column];
                Validate(condition, kind);
                conditions.Add((kind, condition));
            }
        }

        var sortList = requestedSorts.ToList();
        foreach (var fallback in new[] { "UpdatedTime", id })
        {
            if (sortList.All(sort => sort.Column != fallback))
            {
                sortList.Add(new(fallback, Descending: true));
            }
        }
        sorts = sortList.ToArray();
    }

    private static PleasanterFilterGroup Snapshot(PleasanterFilterGroup group, int depth)
    {
        if (depth > 32 || group.Filters.Count == 0 && group.Groups.Count == 0)
        {
            throw new ArgumentException("空の条件グループまたは深すぎる条件は指定できません。", "view");
        }
        return group with
        {
            Filters = group.Filters.Select(filter => filter with { AnyOf = filter.AnyOf.ToArray() }).ToArray(),
            Groups = group.Groups.Select(child => Snapshot(child, depth + 1)).ToArray()
        };
    }

    private static IEnumerable<PleasanterColumnFilter> Leaves(PleasanterFilterGroup group) =>
        group.Filters.Concat(group.Groups.SelectMany(Leaves));

    internal static string EncodeSelection<T>(T value) => JsonSerializer.Serialize(value, SelectionJson);

    internal static string? StandardKind(PleasanterTable table, string name) => name switch
    {
        "Title" or "Body" => "Text",
        "CreatedTime" or "UpdatedTime" => "Date",
        "StartTime" or "CompletionTime" when table == PleasanterTable.Issues => "Date",
        "WorkValue" or "ProgressRate" when table == PleasanterTable.Issues => "Num",
        "Status" or "Manager" or "Owner" or "Creator" or "Updator" or "Ver" => "Int",
        "SiteId" => "Id",
        "IssueId" when table == PleasanterTable.Issues => "Id",
        "ResultId" when table == PleasanterTable.Results => "Id",
        _ => null
    };

    public void Authorize(string settings, ColumnReadAccess access, IReadOnlySet<string>? savedGrid = null, bool searchDocuments = false)
    {
        quickFilters?.Authorize(access);
        var siteColumns = ExtendedColumn.ReadSettings(settings);
        if (searchDocuments && search is { Mode: SavedSearchMode.FullText } && searchPlan is { Values.Length: > 0 })
        {
            attachmentSearch = AttachmentSearch.Create(dbms, siteColumns.Enabled, access);
            if (attachmentSearch is not null)
            {
                searchPlan = search.Compile(dbms, attachmentSearch);
            }
        }
        if (kinds.Keys.Any(name => !joinedFields.ContainsKey(name) && !access.Allows(name, RecordUser.None))
            || (sorts.TakeWhile(sort => sort.Column != id).Any(sort => sort.Column == "UpdatedTime")
                && !access.Allows("UpdatedTime", RecordUser.None))
            || ExtendedColumns.Any(column => !siteColumns.Enabled.Contains(column.Name) && savedGrid?.Contains(column.Name) != true))
        {
            throw new ArgumentException("フィルタまたは並び順に利用できない項目が指定されました。", "view");
        }
        if (LinkTitles is { } linked)
        {
            linked.AuthorizeSource(access);
            nullableNumbers.UnionWith(linked.NullableNumbers());
        }

        // 保存済みビューでは解析済みのリンク条件を使う。
        using var document = JsonDocument.Parse(settings);
        if (search?.SearchesTitle == true && searchPlan is { Values.Length: > 0 })
        {
            var titleColumns = ReadProperty(document.RootElement, "TitleColumns");
            if (!access.Allows("Title", RecordUser.None)
                || (titleColumns.ValueKind == JsonValueKind.Array && titleColumns.EnumerateArray()
                    .Any(column => !access.Allows(column.GetString()!, RecordUser.None))))
            {
                throw new ArgumentException("タイトルの検索に必要な項目を閲覧できません。", "view");
            }
        }
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            var links = property.Name.Equals("Links", StringComparison.OrdinalIgnoreCase);
            if (!links && !property.Name.Equals("Columns", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var definition in property.Value.EnumerateArray())
            {
                if (definition.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var name = ReadProperty(definition, "ColumnName");
                if (name.ValueKind != JsonValueKind.String || !kinds.TryGetValue(name.GetString()!, out var kind))
                {
                    continue;
                }
                var columnName = name.GetString()!;
                if (links && linkColumns?.ContainsKey(columnName) != true)
                {
                    throw new ArgumentException("リンク項目は、この一覧条件に指定できません。", "view");
                }
                if (!links && ReadProperty(definition, "MultipleSelections").ValueKind == JsonValueKind.True)
                {
                    multipleChoices.Add(columnName);
                    if (linkColumns?.ContainsKey(columnName) != true && sorts.Any(sort => sort.Column == columnName))
                    {
                        throw new ArgumentException("複数選択項目は、この並び順に指定できません。", "view");
                    }
                }
                if (kind == "Num" && ReadProperty(definition, "Nullable").ValueKind == JsonValueKind.True)
                {
                    nullableNumbers.Add(name.GetString()!);
                }
            }
        }
        foreach (var filter in filters.Concat(filterGroups.SelectMany(Leaves)))
        {
            var multi = multipleChoices.Contains(filter.Column) || linkColumns?.GetValueOrDefault(filter.Column)?.Multiple == true;
            if (filter.AnyOf.Any(condition =>
                (condition.Operator == PleasanterFilterOperator.ContainsSelection || condition.SelectionArray)
                    && !multi && !joinedFields.ContainsKey(filter.Column)
                || multi && linkColumns?.ContainsKey(filter.Column) != true && !condition.SelectionArray
                    && condition.Operator is not (PleasanterFilterOperator.ContainsSelection or PleasanterFilterOperator.IsBlank)))
            {
                throw new ArgumentException("項目の複数選択設定に対応しないフィルタです。", "view");
            }
        }
    }

    public string FilterSql
    {
        get
        {
            var index = 0;
            return string.Concat(filters.Select(filter => " AND " + ColumnSql(filter))
                .Concat(filterGroups.Select(group => " AND " + GroupSql(group)))) + quickFilters?.Sql(dbms) + searchPlan?.Predicate;

            string GroupSql(PleasanterFilterGroup group) => "(" + string.Join(group.MatchAny ? " OR " : " AND ",
                group.Filters.Select(ColumnSql).Concat(group.Groups.Select(GroupSql))) + ")";

            string ColumnSql(PleasanterColumnFilter filter)
            {
                var expression = "(" + string.Join(" OR ", filter.AnyOf.Select(condition => FilterExpression(filter.Column, condition, index++))) + ")";
                if (!filter.Negated)
                {
                    return expression;
                }
                var joined = joinedFields.ContainsKey(filter.Column);
                var scope = joined ? LinkTitles!.FilterJoined(filter.Column, "1 = 1") + " AND " : "";
                if (kinds[filter.Column] == "Date" && !filter.AnyOf.Any(value => value.Operator == PleasanterFilterOperator.IsBlank))
                {
                    scope += joined ? LinkTitles!.FilterJoined(filter.Column, $"{LinkTitles.FieldValue(filter.Column)} IS NOT NULL") + " AND "
                        : $"r.\"{filter.Column}\" IS NOT NULL AND ";
                }
                return $"({scope}CASE WHEN {expression} THEN 0 ELSE 1 END = 1)";
            }
        }
    }

    public string SortProjection => string.Concat(sorts.Select((sort, index) => $", {SortExpression(sort)} AS \"ViewSort{index}\""));

    public void ConfigureLinkTitles(IReadOnlySet<string> grid, bool display)
    {
        if (linkColumns is null || linkColumns.Count == 0)
        {
            return;
        }
        var projection = display ? grid.Where(linkColumns.ContainsKey).ToArray() : [];
        var order = sorts.Select(sort => sort.Column).Where(linkColumns.ContainsKey).ToArray();
        if (projection.Length > 0 || order.Length > 0 || joinedFields.Count > 0)
        {
            LinkTitles = new(dbms, linkColumns, projection, order, joinedFields);
        }
    }

    public string OrderBy => string.Join(", ", sorts.Select((sort, index) =>
        $"\"ViewSort{index}\"{(sort.Descending ? " DESC" : " ASC")}"));

    public IEnumerable<(string Name, DbType Type, object Value)> Parameters(TimeZoneInfo storedZone)
    {
        for (var index = 0; index < conditions.Count; index++)
        {
            var (kind, condition) = conditions[index];
            if (condition.LinkBlank != LinkBlankMatch.None || condition.Operator == PleasanterFilterOperator.IsBlank)
            {
                continue;
            }
            var (name, type, value) = Parameter($"@viewFilter{index}", kind, condition.Value, storedZone);
            if (condition.Operator is PleasanterFilterOperator.StartsWith or PleasanterFilterOperator.Contains or PleasanterFilterOperator.ContainsSelection)
            {
                var text = condition.Operator == PleasanterFilterOperator.ContainsSelection ? EncodeSelection((string)value) : (string)value;
                var escaped = text.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_")
                    .Replace("[", dbms == PleasanterDbms.SqlServer ? "![" : "[", StringComparison.Ordinal);
                value = (condition.Operator == PleasanterFilterOperator.StartsWith ? "" : "%") + escaped + "%";
            }
            yield return (name, type, value);
            if (condition.Operator == PleasanterFilterOperator.Between)
            {
                yield return Parameter($"@viewUpper{index}", kind, condition.UpperValue!, storedZone);
            }
        }
        if (quickFilters is not null)
        {
            foreach (var parameter in quickFilters.Parameters())
            {
                yield return parameter;
            }
        }
        if (searchPlan is not null)
        {
            for (var index = 0; index < searchPlan.Values.Length; index++)
            {
                yield return ($"@savedSearch{index}", DbType.String, searchPlan.Values[index]);
            }
        }
    }

    private string FilterExpression(string column, PleasanterFilterValue condition, int index)
    {
        var joined = joinedFields.ContainsKey(column);
        if (joined && LinkTitles!.FieldVisible(column) == "1 = 0")
        {
            return "1 = 0";
        }
        var field = joined ? LinkTitles!.FieldValue(column) : $"r.\"{column}\"";
        if (condition.LinkBlank != LinkBlankMatch.None)
        {
            var blank = condition.LinkBlank == LinkBlankMatch.EmptySelection
                ? $"(COALESCE({field}, '') IN ('', '[]'))"
                : $"(COALESCE({field}, '') = '')";
            return joined ? LinkTitles!.FilterJoined(column, blank) : blank;
        }
        if (condition.Operator == PleasanterFilterOperator.IsBlank)
        {
            var blank = kinds[column] switch
            {
                "Class" or "Text" or "Description" when multipleChoices.Contains(column) || condition.SelectionArray =>
                    $"COALESCE({field}, '') IN ('', '[]')",
                "Class" or "Text" or "Description" => $"COALESCE({field}, '') = ''",
                "Int" or "Num" when !nullableNumbers.Contains(column) => $"COALESCE({field}, 0) = 0",
                _ => $"{field} IS NULL"
            };
            return joined ? LinkTitles!.FilterJoined(column, blank) : $"({blank})";
        }
        var parameter = $"@viewFilter{index}";
        var expression = condition.Operator switch
        {
            PleasanterFilterOperator.Equal => $"{field} = {parameter}",
            PleasanterFilterOperator.AtLeast => $"{field} >= {parameter}",
            PleasanterFilterOperator.AtMost => $"{field} <= {parameter}",
            PleasanterFilterOperator.Between => $"{field} BETWEEN {parameter} AND @viewUpper{index}",
            _ => $"{field} {(dbms == PleasanterDbms.PostgreSql ? "ILIKE" : "LIKE")} {parameter} ESCAPE '!'"
        };
        var matchesNull = kinds[column] == "Check" && condition.Value is false
            || (kinds[column] == "Num" && !nullableNumbers.Contains(column) && IncludesZero(condition));
        if (matchesNull)
        {
            expression = $"({expression} OR {field} IS NULL)";
        }
        return joined ? LinkTitles!.FilterJoined(column, expression) : expression;
    }

    private string SortExpression(PleasanterSort sort)
    {
        if (LinkTitles?.Sort(sort.Column) is { } title)
        {
            return title;
        }
        if (sort.Column == "Title")
        {
            return """COALESCE(view_item."Title", '')""";
        }
        var joined = joinedFields.ContainsKey(sort.Column);
        var field = joined ? LinkTitles!.SortJoined(sort.Column) : $"r.\"{sort.Column}\"";
        return kinds.GetValueOrDefault(sort.Column) switch
        {
            "Text" or "Class" or "Description" => $"COALESCE({field}, '')",
            "Check" => $"COALESCE({field}, {(dbms == PleasanterDbms.PostgreSql ? "FALSE" : "0")})",
            "Num" when !nullableNumbers.Contains(sort.Column) => $"COALESCE({field}, 0)",
            _ => field
        };
    }

    private static bool IncludesZero(PleasanterFilterValue value)
    {
        var number = Convert.ToDecimal(value.Value, CultureInfo.InvariantCulture);
        return value.Operator switch
        {
            PleasanterFilterOperator.AtLeast => number <= 0,
            PleasanterFilterOperator.AtMost => number >= 0,
            PleasanterFilterOperator.Between => number <= 0 && Convert.ToDecimal(value.UpperValue, CultureInfo.InvariantCulture) >= 0,
            _ => false
        };
    }

    private static JsonElement ReadProperty(JsonElement item, string name) => item.EnumerateObject()
        .FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static void Validate(PleasanterFilterValue condition, string kind)
    {
        var text = kind is "Text" or "Class" or "Description";
        var allowed = condition.Operator switch
        {
            PleasanterFilterOperator.Equal or PleasanterFilterOperator.IsBlank => true,
            PleasanterFilterOperator.StartsWith or PleasanterFilterOperator.Contains or PleasanterFilterOperator.ContainsSelection => text,
            PleasanterFilterOperator.AtLeast or PleasanterFilterOperator.AtMost or PleasanterFilterOperator.Between
                => !text && kind != "Check",
            _ => false
        };
        if (!allowed || (condition.Operator == PleasanterFilterOperator.Between) != (condition.UpperValue is not null))
        {
            throw new ArgumentException("項目の種類に対応しないフィルタです。", "view");
        }
        if (condition.Operator != PleasanterFilterOperator.IsBlank)
        {
            _ = Parameter("", kind, condition.Value, TimeZoneInfo.Utc);
        }
        if (condition.UpperValue is not null)
        {
            _ = Parameter("", kind, condition.UpperValue, TimeZoneInfo.Utc);
        }
    }

    private static (string Name, DbType Type, object Value) Parameter(
        string name, string kind, object value, TimeZoneInfo storedZone) => (kind, value) switch
    {
        ("Text" or "Class" or "Description", string text) when text.Length > 0 => (name, DbType.String, text),
        ("Check", bool flag) => (name, DbType.Boolean, flag),
        ("Date", DateTimeOffset date) => (name, DbType.DateTime2, TimeZoneInfo.ConvertTime(date, storedZone).DateTime),
        ("Id", int or long) => (name, DbType.Int64, Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        ("Int", int) => (name, DbType.Int32, value),
        ("Num", decimal or int or long) => (name, DbType.Decimal, Convert.ToDecimal(value, CultureInfo.InvariantCulture)),
        _ => throw new ArgumentException("フィルタの値の型が項目に対応していません。", "view")
    };
}
