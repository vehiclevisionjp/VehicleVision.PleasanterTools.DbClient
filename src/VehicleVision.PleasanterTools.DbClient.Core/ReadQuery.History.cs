namespace VehicleVision.PleasanterTools.DbClient;

internal sealed partial class ReadQuery
{
    public string ForHistory(
        PleasanterTable table, IReadOnlyList<ExtendedColumn> fields, bool individual, PleasanterHistoryMode mode)
    {
        var template = Select(table, individual);
        var id = table == PleasanterTable.Issues ? "IssueId" : "ResultId";
        var currentSource = template.Source
            .Replace("/*PAGE_CURSOR*/", "", StringComparison.Ordinal)
            .Replace("/*ITEMS_JOIN*/", "", StringComparison.Ordinal)
            .Replace("/*LINKED_JOINS*/", "", StringComparison.Ordinal)
            .Replace("/*VIEW_WHERE*/", "", StringComparison.Ordinal);
        var projection = string.Concat(fields.Select(field => $", {field.SqlProjection}"));
        var includeCurrent = mode == PleasanterHistoryMode.NormalAndHistory
            ? $"UNION ALL {VersionRows(current: true)}"
            : "";
        var scopeReadable = individual
            ? "EXISTS (SELECT 1 FROM readable_records)"
            : """(sa."PermissionMask" & 1) = 1""";
        const string order = "\"UpdatedTime\" DESC, \"RecordId\" DESC, \"Version\" DESC";
        var paging = dbms == PleasanterDbms.SqlServer
            ? "OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY"
            : "LIMIT @take OFFSET @offset";

        return Quote(template.Authorization + $"""
            , readable_records AS (
                SELECT r."{id}" AS "RecordId", r."SiteId", r."Ver" AS "CurrentVer",
                    {template.RecordContext}, {RecordRoles()} AS "CurrentRecordUsers"
                {currentSource}
            ), versions AS (
                {VersionRows(current: false)}
                {includeCurrent}
            ), page AS (
                SELECT * FROM versions
                ORDER BY {order}
                {paging}
            )
            SELECT page.*, CASE WHEN {scopeReadable} THEN 1 ELSE 0 END AS "ScopeReadable"
            FROM site_access sa LEFT JOIN page ON 1 = 1
            ORDER BY {order};
            """);

        string VersionRows(bool current)
        {
            var tableName = current ? table.ToString() : $"{table}_history";
            var boundary = current ? "=" : "<";
            return $"""
                SELECT r."{id}" AS "RecordId", r."Title", r."CreatedTime", r."UpdatedTime",
                    c."TimeZone", c."DatabaseTimeZone", c."SiteSettings", c."DeptId", c."Membership",
                    c."ColumnPermissionMask", {RecordRoles()} AS "RecordUsers"{projection},
                    c."CurrentRecordUsers", r."Ver" AS "Version", {(current ? 1 : 0)} AS "IsCurrent"
                FROM readable_records c
                JOIN {template.SchemaPrefix}"{tableName}" r
                    ON r."{id}" = c."RecordId" AND r."SiteId" = c."SiteId" AND r."Ver" {boundary} c."CurrentVer"
                """;
        }
    }

    private static string RecordRoles() => $"""
        CASE WHEN r."Manager" = @user THEN {(int)RecordUser.Manager} ELSE 0 END
            + CASE WHEN r."Owner" = @user THEN {(int)RecordUser.Owner} ELSE 0 END
            + CASE WHEN r."Creator" = @user THEN {(int)RecordUser.Creator} ELSE 0 END
            + CASE WHEN r."Updator" = @user THEN {(int)RecordUser.Updator} ELSE 0 END
        """;
}
