using System.Data;
using System.Globalization;
using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient;

/// <summary>一覧の列条件と並び順。列条件はすべて適用し、ソートは指定順に適用する。</summary>
public sealed record PleasanterView
{
    public IReadOnlyList<PleasanterColumnFilter> Filters { get; init; } = [];
    public IReadOnlyList<PleasanterSort> Sorts { get; init; } = [];
    internal SavedSearch? Search { get; init; }
    internal IReadOnlyDictionary<string, SavedLink>? LinkColumns { get; init; }
    internal IReadOnlyDictionary<string, LinkedField> JoinedFields { get; init; } = new Dictionary<string, LinkedField>();
}

/// <summary>同じ列に対し、いずれかの値条件に一致するレコードを取得する。</summary>
public sealed record PleasanterColumnFilter(string Column, IReadOnlyList<PleasanterFilterValue> AnyOf);

public enum PleasanterFilterOperator { Equal, StartsWith, Contains, AtLeast, AtMost, Between }

internal enum LinkBlankMatch { None, EmptyString, EmptySelection }

/// <summary>Between の Value と UpperValue は範囲の両端を含む。</summary>
public sealed record PleasanterFilterValue(PleasanterFilterOperator Operator, object Value, object? UpperValue = null)
{
    internal LinkBlankMatch LinkBlank { get; init; }
}

public sealed record PleasanterSort(string Column, bool Descending = false);

internal sealed class ViewQuery
{
    private readonly PleasanterDbms dbms;
    private readonly List<(string Kind, PleasanterFilterValue Condition)> conditions = [];
    private readonly PleasanterColumnFilter[] filters;
    private readonly PleasanterSort[] sorts;
    private readonly Dictionary<string, string> kinds = new(StringComparer.Ordinal);
    private readonly HashSet<string> nullableNumbers = new(StringComparer.Ordinal);
    private readonly string id;
    private readonly SavedSearch? search;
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
        linkColumns = view.LinkColumns;
        joinedFields = view.JoinedFields;
        LinkTitles = linkTitles;
        searchPlan = search?.Compile(dbms);
        id = table == PleasanterTable.Issues ? "IssueId" : "ResultId";
        filters = view.Filters.Select(filter => filter with { AnyOf = filter.AnyOf.ToArray() }).ToArray();
        var requestedSorts = view.Sorts.ToArray();
        if (requestedSorts.Length > 16 || requestedSorts.Select(sort => sort.Column).Distinct().Count() != requestedSorts.Length
            || filters.Length > 32 || filters.Any(filter => filter.AnyOf.Count == 0) || filters.Sum(filter => filter.AnyOf.Count) > 128)
        {
            throw new ArgumentException("フィルタの数または並び順の指定が無効です。", nameof(view));
        }

        var extended = new List<ExtendedColumn>();
        foreach (var name in filters.Select(filter => filter.Column).Concat(requestedSorts.Select(sort => sort.Column)).Distinct())
        {
            if (joinedFields.TryGetValue(name, out var joinedField))
            {
                extended.Add(ExtendedColumn.Parse(joinedField.Source));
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

        foreach (var filter in filters)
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
                if (linkColumns?.ContainsKey(name.GetString()!) != true
                    && (links || ReadProperty(definition, "MultipleSelections").ValueKind == JsonValueKind.True))
                {
                    throw new ArgumentException("リンク項目と複数選択項目は、この一覧条件に指定できません。", "view");
                }
                if (kind == "Num" && ReadProperty(definition, "Nullable").ValueKind == JsonValueKind.True)
                {
                    nullableNumbers.Add(name.GetString()!);
                }
            }
        }
    }

    public string FilterSql
    {
        get
        {
            var index = 0;
            return string.Concat(filters.Select(filter => " AND (" + string.Join(" OR ",
                filter.AnyOf.Select(condition => FilterExpression(filter.Column, condition, index++))) + ")"))
                + searchPlan?.Predicate;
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
            if (condition.LinkBlank != LinkBlankMatch.None)
            {
                continue;
            }
            var (name, type, value) = Parameter($"@viewFilter{index}", kind, condition.Value, storedZone);
            if (condition.Operator is PleasanterFilterOperator.StartsWith or PleasanterFilterOperator.Contains)
            {
                var escaped = ((string)value).Replace("!", "!!").Replace("%", "!%").Replace("_", "!_")
                    .Replace("[", dbms == PleasanterDbms.SqlServer ? "![" : "[", StringComparison.Ordinal);
                value = (condition.Operator == PleasanterFilterOperator.Contains ? "%" : "") + escaped + "%";
            }
            yield return (name, type, value);
            if (condition.Operator == PleasanterFilterOperator.Between)
            {
                yield return Parameter($"@viewUpper{index}", kind, condition.UpperValue!, storedZone);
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
            return condition.LinkBlank == LinkBlankMatch.EmptySelection
                ? $"(COALESCE({field}, '') IN ('', '[]'))"
                : $"(COALESCE({field}, '') = '')";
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
        return joined ? $"({LinkTitles!.FieldVisible(column)} AND {expression})" : expression;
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
        var field = joined ? LinkTitles!.ProjectedValue(sort.Column) : $"r.\"{sort.Column}\"";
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
            PleasanterFilterOperator.Equal => true,
            PleasanterFilterOperator.StartsWith or PleasanterFilterOperator.Contains => text,
            PleasanterFilterOperator.AtLeast or PleasanterFilterOperator.AtMost or PleasanterFilterOperator.Between
                => !text && kind != "Check",
            _ => false
        };
        if (!allowed || (condition.Operator == PleasanterFilterOperator.Between) != (condition.UpperValue is not null))
        {
            throw new ArgumentException("項目の種類に対応しないフィルタです。", "view");
        }
        _ = Parameter("", kind, condition.Value, TimeZoneInfo.Utc);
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
