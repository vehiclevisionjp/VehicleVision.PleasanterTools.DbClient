using System.Globalization;
using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed record SavedLink(bool Multiple, IReadOnlyList<long> SiteIds);

internal sealed record SavedView(PleasanterView Query, HashSet<string> Grid, ExtendedColumn[] Fields)
{
    public Func<LinkTitles, IEnumerable<PleasanterColumnFilter>>? LinkedFilters { get; init; }
    public Func<LinkTitles, IReadOnlyList<PleasanterFilterGroup>>? LinkedGroups { get; init; }
    public IReadOnlySet<string>? TrustedGrid { get; init; }

    private static readonly string[] UnsupportedOptions =
    [
        "KeepFilterState",
        "KeepSorterState", "ColumnFilterExpressions", "ViewExtensionsHash", "ShowHistory",
        "MergeSessionViewFilters", "MergeSessionViewSorters", "OnSelectingWhere", "OnSelectingOrderBy", "ColumnPlaceholders"
    ];

    public static SavedView? Load(
        string settings, PleasanterTable table, int? viewId, int userId, int deptId, string groupsJson, string userZone,
        DateTimeOffset? now = null, int minimumTimeMilliseconds = 3, PleasanterQuickFilterOptions? quickFilterOptions = null,
        RequestedView? request = null)
    {
        using var json = JsonDocument.Parse(settings);
        var root = json.RootElement;
        var view = viewId.HasValue
            ? Array(Property(root, "Views"))
                .SingleOrDefault(item => Property(item, "Id") is { ValueKind: JsonValueKind.Number } id
                    && id.TryGetInt32(out var candidate) && candidate == viewId)
            : default;
        if (viewId.HasValue && (view.ValueKind == JsonValueKind.Undefined || !CanUse(view, userId, deptId, groupsJson)))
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
        var defaultGrid = configuredColumns.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? DefaultGrid(table)
            : Array(configuredColumns).Select(item => item.GetString() ?? throw new JsonException("一覧項目名が空です。")).ToArray();
        var trustedGrid = defaultGrid.ToHashSet(StringComparer.Ordinal);
        var requested = request?.Definition ?? default;
        var requestGrid = Property(requested, "GridColumns");
        var grid = requestGrid.ValueKind == JsonValueKind.Array
            ? Array(requestGrid).Select(item => item.GetString()!).ToArray()
            : defaultGrid;
        var id = table == PleasanterTable.Issues ? "IssueId" : "ResultId";
        var projected = grid.ToHashSet(StringComparer.Ordinal);
        var links = ReadLinks(root);
        var allowNegation = Property(root, "UseNegativeFilters").ValueKind == JsonValueKind.True;
        var savedNegatives = ReadNegatives(view, allowNegation, strict: false);
        var requestNegatives = ReadNegatives(requested, allowNegation, strict: true);
        var filters = ReadFilterTree(view, savedNegatives, strict: false);
        var requestedFilters = ReadFilterTree(requested, requestNegatives, strict: true);
        var mergedFilters = MergeByName(requestedFilters, filters, entry => entry.Name).ToArray();
        var leaves = mergedFilters.SelectMany(Leaves).ToArray();
        var requestSorts = Object(Property(requested, "ColumnSorterHash")).Select(ReadSort).OfType<PleasanterSort>();
        var savedSorts = Object(Property(view, "ColumnSorterHash")).Select(ReadSort).OfType<PleasanterSort>();
        var sorts = MergeByName(requestSorts, savedSorts, item => item.Column).ToArray();
        var joined = grid.Concat(leaves.Select(filter => filter.Name)).Concat(sorts.Select(sort => sort.Column))
            .Where(name => name.Contains(',')).Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, name => LinkedField.Parse(name, links), StringComparer.Ordinal);
        if (requestGrid.ValueKind == JsonValueKind.Array)
        {
            var enabled = ExtendedColumn.ReadSettings(root).Enabled;
            if (grid.Any(name => !trustedGrid.Contains(name)
                && !enabled.Contains(joined.TryGetValue(name, out var field) ? field.Source.Name : name)
                && ViewQuery.StandardKind(table, name) is null
                && !(table == PleasanterTable.Issues && name == "RemainingWorkValue")))
            {
                throw new ArgumentException("View JSON の一覧にはサイトで有効な項目を指定してください。", "viewJson");
            }
        }
        var fields = grid.Distinct(StringComparer.Ordinal)
            .Where(name => name != id && name is not ("Title" or "CreatedTime" or "UpdatedTime"))
            .Select(name => joined.TryGetValue(name, out var target) ? ExtendedColumn.FromJoined(target)
                : ExtendedColumn.ParseGridColumn(table, name, links.ContainsKey(name))).ToArray();
        var relativeDates = new RelativeDates(userZone, now ?? DateTimeOffset.UtcNow, minimumTimeMilliseconds);
        var top = mergedFilters.Where(filter => filter.Children is null).ToArray();
        var groups = mergedFilters.Where(filter => filter.Children is not null).ToArray();
        var deferredGroups = groups.SelectMany(Leaves).Any(filter => joined.ContainsKey(filter.Name));
        var rootSettings = deferredGroups ? root.Clone() : root;
        return new(new()
        {
            Filters = top.Select(filter => ReadLeaf(filter, null)).OfType<PleasanterColumnFilter>().ToArray(),
            FilterGroups = ReadGroups(groups, null), Sorts = sorts, Search = ReadSearch(root, requested) ?? ReadSearch(root, view),
            QuickFilters = MergeQuickFilters(
                ReadQuickFilters(root, requested, table, userId, requestNegatives, relativeDates, quickFilterOptions),
                ReadQuickFilters(root, view, table, userId, savedNegatives, relativeDates, quickFilterOptions)),
            LinkColumns = links, JoinedFields = joined
        }, projected, fields)
        {
            LinkedFilters = !top.Any(filter => joined.ContainsKey(filter.Name)) ? null
                : titles => top.Where(filter => joined.ContainsKey(filter.Name)).Select(filter => ReadLeaf(filter, titles))
                    .OfType<PleasanterColumnFilter>().ToArray(),
            LinkedGroups = deferredGroups ? titles => ReadGroups(groups, titles) : null,
            TrustedGrid = trustedGrid
        };

        PleasanterColumnFilter? ReadLeaf(FilterEntry filter, LinkTitles? titles)
        {
            PleasanterColumnFilter? parsed;
            if (joined.TryGetValue(filter.Name, out var field))
            {
                if (titles is null)
                {
                    return null;
                }
                using var target = JsonDocument.Parse(titles.Settings(field.SiteId));
                parsed = ReadFilter(target.RootElement, table, field.Name, filter.Value, filter.SearchType,
                    relativeDates, link: null, field.Storage.Name, field.Storage.Kind, requireTextSearchType: filter.Required);
            }
            else
            {
                parsed = ReadFilter(rootSettings, table, filter.Name, filter.Value, filter.SearchType, relativeDates,
                    links.GetValueOrDefault(filter.Name), filter.Name, requireTextSearchType: filter.Required);
            }
            if (parsed is null && filter.Required)
            {
                throw new JsonException("View JSON の列フィルタに値がありません。");
            }
            return parsed is null ? null : parsed with { Negated = filter.Negated };
        }

        PleasanterFilterGroup[] ReadGroups(IEnumerable<FilterEntry> entries, LinkTitles? titles) => entries
            .Select(entry => new PleasanterFilterGroup(entry.Name.StartsWith("or_", StringComparison.Ordinal),
                entry.Children!.Where(child => child.Children is null).Select(child => ReadLeaf(child, titles))
                    .OfType<PleasanterColumnFilter>().ToArray())
            { Groups = ReadGroups(entry.Children!.Where(child => child.Children is not null), titles) })
            .Where(group => group.Filters.Count > 0 || group.Groups.Count > 0).ToArray();
    }

    private sealed record FilterEntry(
        string Name, JsonElement Value, JsonElement SearchType, bool Negated, string Path, bool Required, FilterEntry[]? Children);

    private static IEnumerable<T> MergeByName<T>(IEnumerable<T> preferred, IEnumerable<T> defaults, Func<T, string> name)
    {
        var requested = preferred.ToArray();
        var keys = requested.Select(name).ToHashSet(StringComparer.Ordinal);
        return requested.Concat(defaults.Where(item => !keys.Contains(name(item))));
    }

    private static SavedQuickFilters? MergeQuickFilters(SavedQuickFilters? preferred, SavedQuickFilters? defaults) =>
        preferred is null ? defaults : defaults is null ? preferred : preferred with
        {
            NegateIncomplete = preferred.NegateIncomplete ?? defaults.NegateIncomplete,
            NegateOwn = preferred.NegateOwn ?? defaults.NegateOwn,
            NegateDelay = preferred.NegateDelay ?? defaults.NegateDelay,
            NegateOverdue = preferred.NegateOverdue ?? defaults.NegateOverdue,
            NearCompletion = preferred.NearCompletion ?? defaults.NearCompletion
        };

    private static HashSet<string?> ReadNegatives(JsonElement view, bool allowed, bool strict)
    {
        if (!allowed && !strict)
        {
            return [];
        }
        var entries = Array(Property(view, "ColumnFilterNegatives")).Select(item => item.GetString()).ToHashSet(StringComparer.Ordinal);
        if (!allowed && strict && entries.Count > 0)
        {
            throw new NotSupportedException("View JSON で否定条件を使うには、サイトの否定フィルタを有効にしてください。");
        }
        return allowed ? entries : [];
    }

    private static SavedQuickFilters? ReadQuickFilters(
        JsonElement site, JsonElement view, PleasanterTable table, int userId, IReadOnlySet<string?> negatives,
        RelativeDates dates, PleasanterQuickFilterOptions? options)
    {
        var incomplete = Negation("Incomplete");
        var own = Negation("Own");
        var near = Negation("NearCompletionTime");
        var delay = Negation("Delay");
        var overdue = Negation("Overdue");
        if (table != PleasanterTable.Issues)
        {
            near = delay = overdue = null;
        }
        if (incomplete is null && own is null && near is null && delay is null && overdue is null)
        {
            return null;
        }

        options ??= new();
        (DateTime Start, DateTime End, bool Negated)? range = null;
        if (near is bool notNear)
        {
            var before = Days("NearCompletionTimeBeforeDays", options.NearCompletionTimeBeforeDays);
            var after = Days("NearCompletionTimeAfterDays", options.NearCompletionTimeAfterDays);
            var (today, _) = dates.LocalDay();
            // 標準 API の簡易フィルタは利用者の暦日を保存列と直接比較する。
            range = (today.AddDays(-before), today.AddDays(after + 1d).AddMilliseconds(-dates.MinimumTimeMilliseconds), notNear);
        }
        return new(userId, options.CompletionCode, incomplete, own, delay, overdue, range);

        bool? Negation(string name) => Property(view, name).ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => null,
            JsonValueKind.True => negatives.Contains("ViewFilters_" + name),
            _ => throw new JsonException("保存済みビューの簡易フィルタには真偽値を指定してください。")
        };

        int Days(string name, int fallback)
        {
            var setting = Property(site, name);
            if (setting.ValueKind != JsonValueKind.Number || !setting.TryGetDecimal(out var value))
            {
                return fallback;
            }
            return value is >= int.MinValue and <= int.MaxValue ? Convert.ToInt32(value) : 0;
        }
    }

    private static JsonElement CloneElement(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? default : value.Clone();

    private static IEnumerable<FilterEntry> Leaves(FilterEntry entry) => entry.Children is null ? [entry] : entry.Children.SelectMany(Leaves);

    private static FilterEntry[] ReadFilterTree(JsonElement view, IReadOnlySet<string?> negatives, bool strict)
    {
        var searchTypes = Property(view, "ColumnFilterSearchTypes");
        var entries = ReadEntries(Property(view, "ColumnFilterHash"), "", 0);
        if (strict)
        {
            var leaves = entries.SelectMany(Leaves).ToArray();
            var paths = leaves.Select(item => item.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var flag in new[] { "Incomplete", "Own", "NearCompletionTime", "Delay", "Overdue" })
            {
                if (Property(view, flag).ValueKind == JsonValueKind.True)
                {
                    paths.Add("ViewFilters_" + flag);
                }
            }
            var columns = leaves.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
            if (negatives.Except(paths).Any() || Object(searchTypes).Any(entry => !columns.Contains(entry.Name)))
            {
                throw new JsonException("View JSON の否定または検索方式に対応する条件がありません。");
            }
        }
        return entries;

        FilterEntry[] ReadEntries(JsonElement filters, string prefix, int depth)
        {
            if (depth > 32)
            {
                throw new NotSupportedException("ビューの条件グループが深すぎます。");
            }
            if (strict && filters.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            {
                throw new JsonException("View JSON の条件グループにはオブジェクトを指定してください。");
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            return Object(filters).Where(filter => strict || HasValue(filter.Value) || filter.Value.ValueKind == JsonValueKind.False)
                .Select(filter =>
                {
                    if (strict && (string.IsNullOrWhiteSpace(filter.Name) || filter.Name.Contains('\\') || !names.Add(filter.Name)))
                    {
                        throw new JsonException("View JSON のフィルタ名が正しくありません。");
                    }
                    var path = prefix + filter.Name;
                    if (!filter.Name.StartsWith("or_", StringComparison.Ordinal) && !filter.Name.StartsWith("and_", StringComparison.Ordinal))
                    {
                        if (strict && (!HasValue(filter.Value) && filter.Value.ValueKind != JsonValueKind.False
                            || filter.Value.ValueKind == JsonValueKind.Object))
                        {
                            throw new JsonException("View JSON の列フィルタの値が正しくありません。");
                        }
                        return new FilterEntry(filter.Name, filter.Value.Clone(), CloneElement(Property(searchTypes, filter.Name)),
                            negatives.Contains(path), path, strict, null);
                    }
                    using var json = filter.Value.ValueKind == JsonValueKind.String ? JsonDocument.Parse(filter.Value.GetString()!) : null;
                    var children = ReadEntries(json?.RootElement ?? filter.Value, path + "\\", depth + 1);
                    if (strict && children.Length == 0)
                    {
                        throw new JsonException("View JSON に空の条件グループは指定できません。");
                    }
                    return new(filter.Name, default, default, false, path, strict, children);
                }).ToArray();
        }
    }

    private static SavedSearch? ReadSearch(JsonElement site, JsonElement view)
    {
        var text = Property(view, "Search");
        if (!HasValue(text) || (text.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(text.GetString())))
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

    private static PleasanterSort? ReadSort(JsonProperty sort) => sort.Value.ToString().ToLowerInvariant() switch
    {
        "asc" or "0" => new(sort.Name),
        "desc" or "1" => new(sort.Name, Descending: true),
        "release" or "2" => null,
        _ => throw new NotSupportedException("保存済みビューの並び順を解釈できません。")
    };

    private static PleasanterColumnFilter? ReadFilter(JsonElement settings, PleasanterTable table, string name, JsonElement storedValue,
        JsonElement searchType, RelativeDates relativeDates, SavedLink? link, string storageName, string? storageKind = null,
        bool requireTextSearchType = false)
    {
        var kind = storageKind ?? ViewQuery.StandardKind(table, name) ?? ExtendedColumn.Parse(name).Kind;
        var text = kind is "Text" or "Class" or "Description";
        if (!text && requireTextSearchType && HasValue(searchType))
        {
            throw new NotSupportedException("View JSON の文字列検索タイプは文字列項目に指定してください。");
        }
        var isLink = link is not null;
        var multipleSelection = link?.Multiple == true
            || text && Property(Column(settings, storageName), "MultipleSelections").ValueKind == JsonValueKind.True;
        var (textOperator, multiple) = text
            ? TextMode(settings, searchType, storageName, isLink, multipleSelection)
            : (PleasanterFilterOperator.Equal, kind != "Check");
        using var list = multiple && storedValue.ValueKind == JsonValueKind.String && storedValue.GetString()!.TrimStart().StartsWith('[')
            ? JsonDocument.Parse(storedValue.GetString()!)
            : null;
        var source = list?.RootElement ?? storedValue;
        var values = multiple && source.ValueKind == JsonValueKind.Array ? Array(source).Select(ValueText) : [ValueText(source)];
        var shiftCompletionDate = storageName == "CompletionTime"
            && Property(Column(settings, storageName), "EditorFormat").ToString() is not ("Ymdhm" or "Ymdhms");
        var conditions = isLink || multipleSelection
            ? ReadLinkConditions(values.ToArray(), textOperator, multipleSelection)
            : values.Select(value => ReadCondition(kind, value, textOperator, relativeDates, shiftCompletionDate)).ToArray();
        if (conditions.Length == 0)
        {
            if (isLink || multipleSelection)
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
        if (!TryTextOperator(mode, out var info))
        {
            throw new NotSupportedException("ビューの文字列検索タイプを解釈できません。");
        }
        return (info.Operator, info.Multiple || hasChoices);
    }

    internal static bool TryTextOperator(JsonElement mode, out (PleasanterFilterOperator Operator, bool Multiple) info)
    {
        info = mode.ToString().ToLowerInvariant() switch
        {
            "1" or "partialmatch" => (PleasanterFilterOperator.Contains, false),
            "2" or "exactmatch" => (PleasanterFilterOperator.Equal, false),
            "3" or "forwardmatch" => (PleasanterFilterOperator.StartsWith, false),
            "11" or "partialmatchmultiple" => (PleasanterFilterOperator.Contains, true),
            "12" or "exactmatchmultiple" => (PleasanterFilterOperator.Equal, true),
            "13" or "forwardmatchmultiple" => (PleasanterFilterOperator.StartsWith, true),
            _ => (PleasanterFilterOperator.IsBlank, false)
        };
        return info.Operator != PleasanterFilterOperator.IsBlank;
    }

    private static PleasanterFilterValue[] ReadLinkConditions(
        string[] values, PleasanterFilterOperator mode, bool multiple)
    {
        var blank = PleasanterFilterValue.Blank with { SelectionArray = multiple };
        if (!multiple || mode == PleasanterFilterOperator.Contains)
        {
            return values.Select(value => value == "\t" ? blank
                : new PleasanterFilterValue(multiple ? PleasanterFilterOperator.ContainsSelection : mode, value)
                    { SelectionArray = multiple }).ToArray();
        }
        if (values.Length == 1 && values[0] == "\t" || values.Length == 0 && mode == PleasanterFilterOperator.Equal)
        {
            return [blank];
        }
        var stored = ViewQuery.EncodeSelection(values);
        return mode == PleasanterFilterOperator.StartsWith
            ? [new(mode, stored[..^1]) { SelectionArray = true },
                new(PleasanterFilterOperator.Equal, "\t") { SelectionArray = true, LinkBlank = LinkBlankMatch.EmptyString }]
            : [new(mode, stored) { SelectionArray = true }];
    }

    private static JsonElement Column(JsonElement settings, string name) => Array(Property(settings, "Columns"))
        .FirstOrDefault(item => Property(item, "ColumnName") is { ValueKind: JsonValueKind.String } columnName
            && columnName.ValueEquals(name));

    private static PleasanterFilterValue ReadCondition(
        string kind, string value, PleasanterFilterOperator textOperator, RelativeDates relativeDates, bool shiftCompletionDate)
    {
        if (value == "\t" || (kind is "Text" or "Class" or "Description") && value is " " or "　")
        {
            return PleasanterFilterValue.Blank;
        }
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new NotSupportedException("保存済みビューの空欄条件を解釈できません。");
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
        if (bounds.Length == 1)
        {
            return new(kind == "Date" ? PleasanterFilterOperator.AtLeast : PleasanterFilterOperator.Equal,
                FilterValue(kind, bounds[0], relativeDates.ZoneId, shiftCompletionDate));
        }
        if (bounds[0].Length == 0)
        {
            return new(PleasanterFilterOperator.AtMost, FilterValue(kind, bounds[1], relativeDates.ZoneId, shiftCompletionDate));
        }
        var lower = FilterValue(kind, bounds[0], relativeDates.ZoneId, shiftCompletionDate);
        return bounds[1].Length == 0
            ? new(PleasanterFilterOperator.AtLeast, lower)
            : new(PleasanterFilterOperator.Between, lower, FilterValue(kind, bounds[1], relativeDates.ZoneId, shiftCompletionDate));
    }

    private static object FilterValue(string kind, string value, string userZone, bool shiftCompletionDate) => kind switch
    {
        "Id" when long.TryParse(value, CultureInfo.InvariantCulture, out var id) => id,
        "Int" when int.TryParse(value, CultureInfo.InvariantCulture, out var number) => number,
        "Num" when decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var number) => number,
        "Date" => LocalDate(value, userZone, shiftCompletionDate),
        _ => throw new NotSupportedException("保存済みビューの日付または数値の条件を解釈できません。")
    };

    private static DateTimeOffset LocalDate(string value, string userZone, bool shiftCompletionDate)
    {
        string[] formats = ["yyyy/M/d", "yyyy/M/d H:m", "yyyy/M/d H:m:s.FFFFFFF", "yyyy-M-d", "yyyy-M-d H:m",
            "yyyy-M-d H:m:s.FFFFFFF", "yyyy-M-d'T'H:m:s.FFFFFFF"];
        if (string.IsNullOrWhiteSpace(userZone)
            || !DateTime.TryParseExact(value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new NotSupportedException("保存済みビューの日付条件には固定日時と利用者のタイムゾーンが必要です。");
        }
        if (shiftCompletionDate)
        {
            date = date.AddDays(1);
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
            var (day, zone) = LocalDay();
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

        public (DateTime Day, TimeZoneInfo Zone) LocalDay()
        {
            if (string.IsNullOrWhiteSpace(ZoneId))
            {
                throw new NotSupportedException("相対日付のフィルタには利用者のタイムゾーンが必要です。");
            }
            var zone = TimeZoneInfo.FindSystemTimeZoneById(ZoneId.Trim());
            return (TimeZoneInfo.ConvertTime(Now, zone).Date, zone);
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
