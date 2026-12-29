using System.Data;
using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed class LinkTitles
{
    private static readonly (RecordUser Role, string Name)[] RecordRoles =
    [
        (RecordUser.Manager, "Manager"), (RecordUser.Owner, "Owner"),
        (RecordUser.Creator, "Creator"), (RecordUser.Updator, "Updator")
    ];

    private readonly PleasanterDbms dbms;
    private readonly IReadOnlyDictionary<string, SavedLink> links;
    private readonly HashSet<string> display;
    private readonly Dictionary<long, string> siteParameters;
    private readonly List<Site> sites = [];
    private readonly IReadOnlyDictionary<string, LinkedField> joinedFields;
    private readonly Dictionary<(string Source, long Site), string> joinedAliases;
    private readonly Dictionary<string, FieldPlan> joinedPlans = new(StringComparer.Ordinal);

    public LinkTitles(PleasanterDbms dbms, IReadOnlyDictionary<string, SavedLink> links,
        IEnumerable<string> display, IEnumerable<string> sorts, IReadOnlyDictionary<string, LinkedField>? joined = null)
    {
        this.dbms = dbms;
        this.links = links;
        this.display = display.ToHashSet(StringComparer.Ordinal);
        joinedFields = joined ?? new Dictionary<string, LinkedField>();
        joinedAliases = joinedFields.Values.Select(field => (field.Source, field.SiteId)).Distinct()
            .Select((field, index) => (field, alias: $"linked{index}")).ToDictionary(pair => pair.field, pair => pair.alias);
        siteParameters = this.display.Concat(sorts).Distinct(StringComparer.Ordinal)
            .Where(links.ContainsKey).SelectMany(name => links[name].SiteIds).Concat(joinedFields.Values.Select(field => field.SiteId))
            .Distinct().Order()
            .Select((id, index) => (id, name: $"@linkSite{index}"))
            .ToDictionary(pair => pair.id, pair => pair.name);
    }

    public string SiteParameters => string.Join(", ", siteParameters.Values);
    public bool DisplaysMultiple(string name) => display.Contains(name) && links[name].Multiple;
    public bool Displays(string name) => display.Contains(name);
    public string Settings(long id) => sites.FirstOrDefault(site => site.Id == id)?.Settings is { Length: > 0 } settings
        && !string.IsNullOrWhiteSpace(settings) ? settings : "{}";

    public IEnumerable<(string Name, DbType Type, object Value)> Parameters(bool context = false)
    {
        foreach (var (id, parameter) in siteParameters)
        {
            yield return (parameter, DbType.Int64, id);
        }
        if (!context)
        {
            for (var index = 0; index < sites.Count; index++)
            {
                yield return ($"@linkSettings{index}", DbType.String, sites[index].Settings);
                yield return ($"@linkMask{index}", DbType.Int64, sites[index].Mask);
            }
        }
    }

    public void AddSite(long id, string table, string settings, long mask, int user, int dept, string groups)
    {
        if (table is not ("Issues" or "Results"))
        {
            return;
        }
        try
        {
            var normalized = string.IsNullOrWhiteSpace(settings) ? "{}" : settings;
            using var json = JsonDocument.Parse(normalized);
            var configurations = json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value,
                StringComparer.OrdinalIgnoreCase);
            if (HasEntries(configurations.GetValueOrDefault("ServerScripts"))
                || HasEntries(configurations.GetValueOrDefault("IntegratedSites")))
            {
                return;
            }
            var titleColumns = configurations.GetValueOrDefault("TitleColumns");
            var columns = titleColumns.ValueKind == JsonValueKind.Array
                ? titleColumns.EnumerateArray().Select(column => column.GetString()!).Prepend("Title").ToArray()
                : ["Title"];
            var access = new ColumnReadAccess(normalized, user, dept, groups, mask);
            var targetColumns = configurations.GetValueOrDefault("Columns");
            var nullable = targetColumns.ValueKind == JsonValueKind.Array ? targetColumns.EnumerateArray()
                .Where(column => column.ValueKind == JsonValueKind.Object
                    && Property(column, "Nullable").ValueKind == JsonValueKind.True)
                .Select(column => Property(column, "ColumnName"))
                .Where(name => name.ValueKind == JsonValueKind.String)
                .Select(name => name.GetString()!).ToHashSet(StringComparer.Ordinal) : [];
            sites.Add(new(id, table, settings, mask, access, columns, nullable));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            return;
        }
    }

    public string VisibleItems(string prefix, string principal)
    {
        if (sites.Count == 0)
        {
            return $"""
                , link_records AS (
                    SELECT "ReferenceId", "SiteId", "Title" FROM {prefix}"Items" WHERE 1 = 0
                ), link_items AS (
                    SELECT "ReferenceId", "SiteId", "Title" FROM link_records
                )
                """;
        }
        var siteRules = sites.Select((site, index) =>
        {
            var settings = dbms switch
            {
                PleasanterDbms.PostgreSql => $"""ls."SiteSettings" COLLATE "C" = @linkSettings{index}""",
                PleasanterDbms.SqlServer => $"""
                    CONVERT(varbinary(max), CONVERT(nvarchar(max), ls."SiteSettings")) = CONVERT(varbinary(max), @linkSettings{index})
                    AND DATALENGTH(CONVERT(nvarchar(max), ls."SiteSettings")) = DATALENGTH(@linkSettings{index})
                    """,
                _ => $"""CAST(ls."SiteSettings" AS BINARY) = CAST(@linkSettings{index} AS BINARY)"""
            };
            return $"""
                (ls."SiteId" = {siteParameters[site.Id]} AND ls."ReferenceType" = '{site.Table}'
                 AND ls."PermissionMask" = @linkMask{index} AND {settings})
                """;
        });
        var titleRules = sites.Select(site =>
        {
            var condition = Allowed(site.Access, site.TitleColumns, "lr");
            if (condition is null)
            {
                return "1 = 0";
            }
            var siteMatch = $"""li."SiteId" = {siteParameters[site.Id]}""";
            return condition == "1 = 1" ? siteMatch : $"""
                ({siteMatch} AND EXISTS (
                    SELECT 1 FROM {prefix}"{site.Table}" lr
                    WHERE lr."{site.IdColumn}" = li."ReferenceId" AND lr."SiteId" = li."SiteId" AND {condition}
                ))
                """;
        });
        var materialization = dbms == PleasanterDbms.PostgreSql ? " NOT MATERIALIZED" : "";
        return $"""
            , link_records AS{materialization} (
                SELECT li."ReferenceId", li."SiteId", li."Title"
                FROM {prefix}"Items" li
                JOIN link_access ls ON ls."SiteId" = li."SiteId" AND ls."ReferenceType" = li."ReferenceType"
                CROSS JOIN principal p
                WHERE ((ls."PermissionMask" & 1) = 1 OR EXISTS (
                        SELECT 1 FROM {prefix}"Permissions" a
                        WHERE a."ReferenceId" = li."ReferenceId" AND (a."PermissionType" & 1) = 1 AND {principal}
                    ))
                    AND ({string.Join(" OR ", siteRules)})
            ), link_items AS{materialization} (
                SELECT li."ReferenceId", li."SiteId", li."Title" FROM link_records li
                WHERE ({string.Join(" OR ", titleRules)})
            )
            """;
    }

    public string? Sort(string name) => links.TryGetValue(name, out var link)
        ? $"(SELECT lt.\"Title\" FROM link_items lt WHERE {Target(link, $"r.\"{name}\"")})"
        : null;

    public void AuthorizeSource(ColumnReadAccess sourceAccess)
    {
        foreach (var field in joinedFields.Values)
        {
            var site = sites.FirstOrDefault(site => site.Id == field.SiteId);
            if (site is null)
            {
                continue;
            }
            if (!field.Supports(site.Table == "Issues" ? PleasanterTable.Issues : PleasanterTable.Results))
            {
                throw new NotSupportedException($"リンク先のテーブルに項目がありません: {field.Name}");
            }
            var alias = joinedAliases[(field.Source, field.SiteId)];
            var targetColumns = field.Storage.Name == "Title" ? site.TitleColumns
                : field.Storage.StorageColumns().Select(column => column.Name).Prepend(field.Storage.Name);
            var source = Allowed(sourceAccess, [field.Source, field.Name], "r");
            var target = Allowed(site.Access, targetColumns, alias);
            if (source is not null && target is not null)
            {
                joinedPlans[field.Name] = new(field, site, alias,
                    $"""{alias}."{site.IdColumn}" IS NOT NULL AND {source} AND {target}""");
            }
        }
    }

    public IEnumerable<(PleasanterTable Table, ExtendedColumn Column)> StorageColumns() => joinedPlans.Values
        .SelectMany(plan => plan.Field.Storage.StorageColumns().Select(column =>
            (plan.Site.Table == "Issues" ? PleasanterTable.Issues : PleasanterTable.Results, column)));

    public IEnumerable<string> NullableNumbers() => joinedPlans.Values
        .Where(plan => plan.Field.Storage.Kind == "Num" && plan.Site.NullableNumbers.Contains(plan.Field.Storage.Name))
        .Select(plan => plan.Field.Name);

    public string Joins(string prefix) => string.Join(" ", joinedPlans.Values.DistinctBy(plan => plan.Alias).Select(plan =>
        $"""
        LEFT JOIN {prefix}"{plan.Site.Table}" {plan.Alias}
            ON {plan.Alias}."SiteId" = {siteParameters[plan.Site.Id]}
            AND {plan.Alias}."{plan.Site.IdColumn}" = {AsId($"r.\"{plan.Field.Source}\"")}
            AND EXISTS (SELECT 1 FROM link_records lr WHERE lr."SiteId" = {plan.Alias}."SiteId"
                AND lr."ReferenceId" = {plan.Alias}."{plan.Site.IdColumn}")
            AND EXISTS (SELECT 1 FROM {prefix}"Links" le WHERE le."SourceId" = @site
                AND le."DestinationId" = {plan.Alias}."SiteId")
        """));

    public string FieldVisible(string name) => joinedPlans.TryGetValue(name, out var plan) ? plan.Visible : "1 = 0";

    public string ProjectedValue(string name) => joinedPlans.ContainsKey(name)
        ? $"CASE WHEN {FieldVisible(name)} THEN {FieldValue(name)} END"
        : "NULL";

    public string FieldValue(string name)
    {
        if (!joinedPlans.TryGetValue(name, out var plan))
        {
            return "NULL";
        }
        return plan.Field.Storage.Name == "RemainingWorkValue"
            ? $"""{plan.Alias}."WorkValue" * (1 - {plan.Alias}."ProgressRate" / 100.0)"""
            : $"""{plan.Alias}."{plan.Field.Storage.Name}" """.TrimEnd();
    }

    public string VisibilityAlias(string name) => $"Visible:{name}";

    private static string? Allowed(ColumnReadAccess access, IEnumerable<string> columns, string alias)
    {
        var conditions = new List<string>();
        foreach (var column in columns.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (access.Allows(column, RecordUser.None))
            {
                continue;
            }
            var roles = RecordRoles.Where(role => access.Allows(column, role.Role)).ToArray();
            if (roles.Length == 0)
            {
                return null;
            }
            conditions.Add("(" + string.Join(" OR ", roles.Select(role => $"""{alias}."{role.Name}" = @user""")) + ")");
        }
        return conditions.Count == 0 ? "1 = 1" : string.Join(" AND ", conditions);
    }

    public string? Display(string name)
    {
        if (!display.Contains(name))
        {
            return null;
        }
        var value = $"r.\"{name}\"";
        var link = links[name];
        if (!link.Multiple)
        {
            return $"""
                CASE WHEN COALESCE({value}, '') = '' THEN NULL
                    ELSE COALESCE({Sort(name)}, CONCAT('? ', {value})) END AS "{name}"
                """;
        }

        var raw = dbms == PleasanterDbms.SqlServer ? $"CONVERT(nvarchar(max), {value})" : value;
        var fallback = $"""
            CASE WHEN (SELECT COUNT(*) FROM link_access ls
                WHERE ls."SiteId" IN ({SiteList(link)}) AND (ls."PermissionMask" & 1) = 1) = {link.SiteIds.Count}
                AND COALESCE(entry.value, '') <> '' THEN CONCAT('? ', entry.value) ELSE entry.value END
            """;
        var from = dbms switch
        {
            PleasanterDbms.PostgreSql => $$"""
                json_array_elements_text(CASE WHEN {{raw}} ~ '^[[:space:]]*\[([[:space:]]*("([^"\x5c]|\x5c.)*"|[0-9]+)[[:space:]]*(,[[:space:]]*("([^"\x5c]|\x5c.)*"|[0-9]+)[[:space:]]*)*)?[[:space:]]*\][[:space:]]*$'
                    THEN CAST({{raw}} AS json) ELSE json_build_array(COALESCE({{raw}}, '')) END) WITH ORDINALITY AS entry(value, position)
                """,
            PleasanterDbms.SqlServer => $"""
                OPENJSON(CASE WHEN ISJSON({raw}) = 1 AND LEFT(LTRIM({raw}), 1) = '['
                    THEN {raw} ELSE CONCAT('[', '"', STRING_ESCAPE(COALESCE({raw}, ''), 'json'), '"', ']') END) entry
                """,
            _ => $"""
                JSON_TABLE(CASE WHEN JSON_VALID({raw}) AND LEFT(LTRIM({raw}), 1) = '['
                    THEN {raw} ELSE JSON_ARRAY(COALESCE({raw}, '')) END, '$[*]' COLUMNS (position FOR ORDINALITY, value VARCHAR(1024) PATH '$')) entry
                """
        };
        var join = $"""FROM {from} LEFT JOIN link_items lt ON {Target(link, "entry.value")}""";
        return dbms switch
        {
            PleasanterDbms.PostgreSql => $"""
                (SELECT CAST(json_agg(json_build_object('Position', entry.position, 'Text', COALESCE(lt."Title", {fallback}))) AS text)
                 {join}) AS "{name}"
                """,
            PleasanterDbms.SqlServer => $"""
                (SELECT CONVERT(int, entry.[key]) AS "Position", COALESCE(lt."Title", {fallback}) AS "Text"
                 {join} FOR JSON PATH) AS "{name}"
                """,
            _ => $"""
                (SELECT CAST(JSON_ARRAYAGG(JSON_OBJECT('Position', entry.position, 'Text', COALESCE(lt."Title", {fallback}))) AS CHAR)
                 {join}) AS "{name}"
                """
        };
    }

    private string Target(SavedLink link, string value) =>
        $"""lt."ReferenceId" = {AsId(value)} AND lt."SiteId" IN ({SiteList(link)})""";

    private string SiteList(SavedLink link) => string.Join(", ", link.SiteIds.Select(id => siteParameters[id]));

    private string AsId(string value) => dbms switch
    {
        PleasanterDbms.PostgreSql => $$"""
            CAST(CASE WHEN {{value}} ~ '^[0-9]{1,18}$' OR
                ({{value}} ~ '^[0-9]{19}$' AND {{value}} COLLATE "C" <= '9223372036854775807')
                THEN {{value}} END AS bigint)
            """,
        PleasanterDbms.SqlServer => $"TRY_CONVERT(bigint, {value})",
        _ => $$"""
            CAST(CASE WHEN {{value}} REGEXP '^[0-9]{1,18}$' OR
                ({{value}} REGEXP '^[0-9]{19}$' AND CAST({{value}} AS BINARY) <= '9223372036854775807')
                THEN {{value}} END AS SIGNED)
            """
    };

    public static string ReadMultiple(string json)
    {
        var selections = JsonSerializer.Deserialize<Selection[]>(json) ?? [];
        return string.Join(", ", selections.OrderBy(item => item.Position).Select(item => item.Text));
    }

    private static bool HasEntries(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => false,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        _ => true
    };

    private static JsonElement Property(JsonElement item, string name) => item.EnumerateObject()
        .FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private sealed record Site(long Id, string Table, string Settings, long Mask, ColumnReadAccess Access,
        IReadOnlyList<string> TitleColumns, IReadOnlySet<string> NullableNumbers)
    {
        public string IdColumn => Table == "Issues" ? "IssueId" : "ResultId";
    }
    private sealed record FieldPlan(LinkedField Field, Site Site, string Alias, string Visible);
    private sealed record Selection(int Position, string Text);
}
