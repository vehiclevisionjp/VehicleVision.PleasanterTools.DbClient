namespace VehicleVision.PleasanterTools.DbClient;

internal sealed partial class ReadQuery
{
    private readonly Template issues;
    private readonly Template results;
    private readonly Template issueById;
    private readonly Template resultById;
    private readonly bool mysql;
    private readonly PleasanterDbms dbms;

    public string? Schema { get; }

    public ReadQuery(PleasanterDbms dbms, string? schema, bool readDatabaseTimeZone)
    {
        var defaultSchema = dbms switch
        {
            PleasanterDbms.PostgreSql => "public",
            PleasanterDbms.SqlServer => "dbo",
            PleasanterDbms.MySql => null,
            _ => throw new ArgumentOutOfRangeException(nameof(dbms))
        };
        schema ??= defaultSchema;
        if (schema is not null && (schema.Length == 0 || schema.Length > 63
            || schema.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.'))))
        {
            throw new ArgumentException("スキーマ名には英数字、アンダースコア、ドットを指定してください。", nameof(schema));
        }

        Schema = schema;
        this.dbms = dbms;
        mysql = dbms == PleasanterDbms.MySql;
        issues = Build(dbms, schema, "Issues", "IssueId", readDatabaseTimeZone, individual: false);
        results = Build(dbms, schema, "Results", "ResultId", readDatabaseTimeZone, individual: false);
        issueById = Build(dbms, schema, "Issues", "IssueId", readDatabaseTimeZone, individual: true);
        resultById = Build(dbms, schema, "Results", "ResultId", readDatabaseTimeZone, individual: true);
    }

    public string For(PleasanterTable table, IReadOnlyList<ExtendedColumn>? fields = null, bool includeTotalCount = false)
        => Render(Select(table), fields, includeTotalCount: includeTotalCount);

    public string ForRecord(PleasanterTable table, IReadOnlyList<ExtendedColumn> fields)
        => Render(Select(table, individual: true), fields);

    public string ForView(PleasanterTable table, IReadOnlyList<ExtendedColumn> fields, ViewQuery view,
        bool includeTotalCount = false)
    {
        var template = Select(table);
        return Render(template, fields, view, includeTotalCount);
    }

    public string ForViewContext(PleasanterTable table)
    {
        var template = Select(table);
        return Quote(template.Authorization + template.ViewContext + """ SELECT * FROM view_context;""");
    }

    public string ForLinkContext(PleasanterTable table, LinkTitles titles)
    {
        var template = Select(table);
        return Quote(template.Authorization + template.LinkAccess(titles.SiteParameters)
            + """ SELECT "SiteId", "ReferenceType", "SiteSettings", "PermissionMask" FROM link_access;""");
    }

    private Template Select(PleasanterTable table, bool individual = false) => table switch
    {
        PleasanterTable.Issues => individual ? issueById : issues,
        PleasanterTable.Results => individual ? resultById : results,
        _ => throw new ArgumentOutOfRangeException(nameof(table))
    };

    private string Render(Template template, IReadOnlyList<ExtendedColumn>? fields, ViewQuery? view = null,
        bool includeTotalCount = false)
    {
        var titles = view?.LinkTitles;
        var projection = fields is { Count: > 0 }
            ? ", " + string.Join(", ", fields.Select(field => field.Joined is not null
                ? $"""{titles!.ProjectedValue(field.Name)} AS "{titles.FieldAlias(field.Name)}" """
                : titles?.Display(field.Name) ?? field.SqlProjection))
                + string.Concat(fields.Where(field => field.Joined is not null && !titles!.ProjectsMultiple(field.Name)).Select(field =>
                    $""", CASE WHEN {titles!.FieldVisible(field.Name)} THEN 1 ELSE 0 END AS "{titles.VisibilityAlias(field.Name)}" """))
            : "";
        var sql = template.Authorization;
        if (view is not null)
        {
            sql += template.ViewContext + template.ViewGuard;
        }
        if (titles is not null)
        {
            sql += template.LinkAccess(titles.SiteParameters) + titles.VisibleItems(template.SchemaPrefix, MatchesPrincipal());
        }
        var source = template.Source
            .Replace("/*ITEMS_JOIN*/", view?.RequiresItems == true ? template.ItemsJoin : "", StringComparison.Ordinal)
            .Replace("/*LINKED_JOINS*/", titles?.Joins(template.SchemaPrefix) ?? "", StringComparison.Ordinal)
            .Replace("/*VIEW_WHERE*/", view is null ? "" : "AND EXISTS (SELECT 1 FROM view_current)" + view.FilterSql, StringComparison.Ordinal);
        if (includeTotalCount)
        {
            sql += $"""
                , result_count AS (
                    SELECT {template.CountExpression} AS "TotalCount"
                    {source.Replace("/*PAGE_CURSOR*/", "", StringComparison.Ordinal)}
                )
                """;
        }
        sql += template.Page
            .Replace("/*FIELDS*/", projection + view?.SortProjection, StringComparison.Ordinal)
            .Replace("/*PAGE_SOURCE*/", source.Replace("/*PAGE_CURSOR*/", template.Cursor, StringComparison.Ordinal), StringComparison.Ordinal)
            .Replace("/*TOTAL_COUNT*/", includeTotalCount ? """result_count."TotalCount", """ : "", StringComparison.Ordinal)
            .Replace("/*COUNT_JOIN*/", includeTotalCount ? "CROSS JOIN result_count" : "", StringComparison.Ordinal)
            .Replace("/*ATTACHMENT_TABLE*/", template.AttachmentTable, StringComparison.Ordinal)
            .Replace("/*INNER_ORDER*/", view?.OrderBy ?? template.DefaultOrder, StringComparison.Ordinal)
            .Replace("/*OUTER_ORDER*/", view?.OrderBy ?? """page."RecordId" """, StringComparison.Ordinal)
            .Replace("/*VIEW_STATUS*/", view is null ? "" : "CASE WHEN EXISTS (SELECT 1 FROM view_current) THEN 1 ELSE 0 END,",
                StringComparison.Ordinal);
        return Quote(sql.Replace("/*LINK_SCHEMA*/", template.SchemaPrefix, StringComparison.Ordinal));
    }

    private string Quote(string sql) => mysql ? sql.Replace('"', '`') : sql;

    private sealed record Template(
        string Authorization, string Page, string Source, string Cursor, string CountExpression,
        string ViewContext, string ViewGuard, string ItemsJoin, string AttachmentTable,
        string DefaultOrder, string SchemaPrefix, Func<string, string> LinkAccess, string AttachmentScope);

    private static Template Build(
        PleasanterDbms dbms, string? schema, string table, string id, bool readDatabaseTimeZone, bool individual)
    {
        var pg = dbms == PleasanterDbms.PostgreSql;
        var sqlServer = dbms == PleasanterDbms.SqlServer;
        var qualifier = schema is null ? "" : $"\"{schema}\".";
        var prefix = sqlServer ? """
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            IF NOT EXISTS (
                SELECT 1 FROM sys.databases
                WHERE database_id = DB_ID() AND is_read_committed_snapshot_on = 1
            ) THROW 50001, 'Pleasanter DB client requires READ_COMMITTED_SNAPSHOT.', 1;
            """ : "";
        var active = pg ? "FALSE" : "0";
        var zone = !readDatabaseTimeZone ? "NULL" : dbms switch
        {
            PleasanterDbms.PostgreSql => "current_setting('TimeZone')",
            PleasanterDbms.SqlServer => "CURRENT_TIMEZONE_ID()",
            _ => "CASE WHEN @@session.time_zone = 'SYSTEM' AND @@system_time_zone IN ('UTC', 'GMT') THEN 'UTC' ELSE @@session.time_zone END",
        };
        const string restrictedSettings = "'serverscripts', 'integratedsites'";
        var supportedSite = pg ? $$"""
            json_typeof(CAST(s."SiteSettings" AS json)) = 'object'
            AND NOT EXISTS (
                SELECT 1 FROM json_each(CASE
                    WHEN json_typeof(CAST(s."SiteSettings" AS json)) = 'object'
                    THEN CAST(s."SiteSettings" AS json) ELSE '{}'::json END) AS property
                WHERE lower(property.key COLLATE "C") IN ({{restrictedSettings}})
                  AND CAST(property.value AS jsonb) NOT IN ('null'::jsonb, '[]'::jsonb)
            )
            """ : sqlServer ? $$"""
            ISJSON(s."SiteSettings") = 1 AND LEFT(LTRIM(s."SiteSettings"), 1) = '{'
            AND NOT EXISTS (
                SELECT 1 FROM OPENJSON(CASE
                    WHEN ISJSON(s."SiteSettings") = 1 THEN s."SiteSettings" ELSE N'{}' END) AS property
                WHERE LOWER(property.[key] COLLATE Latin1_General_100_BIN2) IN ({{restrictedSettings}})
                  AND property.[type] <> 0
                  AND NOT (property.[type] = 4 AND NOT EXISTS (SELECT 1 FROM OPENJSON(
                      CASE WHEN property.[type] = 4 THEN property.[value] ELSE N'[]' END)))
            )
            """ : $$"""
            JSON_TYPE(CASE WHEN JSON_VALID(s."SiteSettings") THEN s."SiteSettings" ELSE '{}' END) = 'OBJECT'
            AND JSON_VALID(s."SiteSettings")
            AND NOT EXISTS (
                SELECT 1
                FROM JSON_TABLE(
                    COALESCE(JSON_KEYS(CASE WHEN JSON_VALID(s."SiteSettings") THEN s."SiteSettings" ELSE '{}' END), JSON_ARRAY()),
                    '$[*]' COLUMNS (setting_key VARCHAR(255) PATH '$')
                ) AS property
                WHERE LOWER(property.setting_key) IN ({{restrictedSettings}})
                  AND JSON_TYPE(JSON_EXTRACT(s."SiteSettings", CONCAT('$.', JSON_QUOTE(property.setting_key)))) <> 'NULL'
                  AND NOT (
                    JSON_TYPE(JSON_EXTRACT(s."SiteSettings", CONCAT('$.', JSON_QUOTE(property.setting_key)))) = 'ARRAY'
                    AND JSON_LENGTH(JSON_EXTRACT(s."SiteSettings", CONCAT('$.', JSON_QUOTE(property.setting_key)))) = 0
                  )
            )
            """;
        var groups = dbms switch
        {
            PleasanterDbms.PostgreSql => """COALESCE(CAST(JSON_AGG(m."GroupId") AS text), '[]')""",
            PleasanterDbms.SqlServer => """CONCAT('[', STRING_AGG(CONVERT(varchar(max), m."GroupId"), ','), ']')""",
            _ => """COALESCE(CAST(JSON_ARRAYAGG(m."GroupId") AS CHAR), '[]')"""
        };
        var sitePermissions = sqlServer
            ? string.Join(" | ", Enum.GetValues<SitePermission>()
                .Where(permission => permission != SitePermission.NotSet)
                .Select(permission => $"""COALESCE(MAX(a."PermissionType" & CAST({(long)permission} AS bigint)), 0)"""))
            : """COALESCE(BIT_OR(a."PermissionType"), 0)""";
        var lockedPermissions = (long)(SitePermission.Read | SitePermission.Export | SitePermission.SendMail);
        var knownPermissions = Enum.GetValues<SitePermission>().Sum(permission => (long)permission);
        var permissionLimit = $"""CASE WHEN t."LockedUser" > 0 THEN {lockedPermissions} ELSE {knownPermissions} END""";
        if (sqlServer)
        {
            permissionLimit = $"CAST({permissionLimit} AS bigint)";
        }

        const string siteRead = """(sa."PermissionMask" & 1) = 1""";
        var recordRead = $"""
            ({siteRead} OR EXISTS (
                SELECT 1 FROM {qualifier}"Permissions" a
                WHERE a."ReferenceId" = r."{id}"
                    AND (a."PermissionType" & 1) = 1 AND {MatchesPrincipal()}
            ))
            """;
        var scope = individual ? $"""r."{id}" = @record AND {recordRead}""" : siteRead;
        var cursor = individual ? "" : $"""r."{id}" > @after AND""";
        var countExpression = $"""{(sqlServer ? "COUNT_BIG" : "COUNT")}(DISTINCT r."{id}")""";
        var paging = individual ? "" : $"""
            ORDER BY /*INNER_ORDER*/
            {(sqlServer ? "OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY" : "LIMIT @take OFFSET @offset")}
            """;
        var recordUsers = $"""
            CASE WHEN r."Manager" = @user THEN {(int)RecordUser.Manager} ELSE 0 END
                + CASE WHEN r."Owner" = @user THEN {(int)RecordUser.Owner} ELSE 0 END
                + CASE WHEN r."Creator" = @user THEN {(int)RecordUser.Creator} ELSE 0 END
                + CASE WHEN r."Updator" = @user THEN {(int)RecordUser.Updator} ELSE 0 END
            """;

        var authorization = $"""
            {prefix}
            WITH principal AS (
                SELECT u."UserId", d."DeptId", u."TimeZone"
                FROM {qualifier}"Users" u
                LEFT JOIN {qualifier}"Depts" d ON d."TenantId" = u."TenantId"
                    AND d."DeptId" = u."DeptId" AND d."DeptId" > 0 AND d."Disabled" = {active}
                WHERE u."TenantId" = @tenant AND u."UserId" = @user
                    AND u."Disabled" = {active} AND u."Lockout" = {active}
            ), membership AS (
                SELECT g."GroupId"
                FROM principal p
                JOIN {qualifier}"GroupMembers" m ON m."UserId" = p."UserId" OR m."DeptId" = p."DeptId"
                JOIN {qualifier}"Groups" g ON g."GroupId" = m."GroupId"
                    AND g."TenantId" = @tenant AND g."Disabled" = {active}
            ), target AS (
                SELECT s."SiteId", permission_source."SiteId" AS "PermissionSiteId", s."SiteSettings", s."LockedUser"
                FROM {qualifier}"Sites" s
                LEFT JOIN {qualifier}"Sites" inherited ON inherited."TenantId" = s."TenantId"
                    AND inherited."SiteId" = s."InheritPermission"
                LEFT JOIN {qualifier}"Sites" permission_source ON permission_source."TenantId" = inherited."TenantId"
                    AND permission_source."SiteId" = inherited."InheritPermission"
                WHERE s."TenantId" = @tenant AND s."SiteId" = @site AND s."ReferenceType" = '{table}'
                    AND {supportedSite}
            ), site_access AS (
                SELECT {sitePermissions} AS "PermissionMask"
                FROM target t CROSS JOIN principal p
                JOIN {qualifier}"Permissions" a ON a."ReferenceId" = t."PermissionSiteId"
                WHERE {MatchesPrincipal()}
            )
            """;
        var source = $"""
            FROM target t
            CROSS JOIN principal p
            CROSS JOIN site_access sa
            JOIN {qualifier}"{table}" r ON r."SiteId" = t."SiteId"
            /*ITEMS_JOIN*/
            /*LINKED_JOINS*/
            WHERE /*PAGE_CURSOR*/ {scope} /*VIEW_WHERE*/
            """;
        var page = $"""
            , page AS (
                SELECT r."{id}" AS "RecordId", r."Title", r."CreatedTime", r."UpdatedTime",
                    p."TimeZone", {zone} AS "DatabaseTimeZone", t."SiteSettings", p."DeptId",
                    (SELECT {groups} FROM membership m) AS "Membership",
                    sa."PermissionMask" & {permissionLimit} AS "ColumnPermissionMask",
                    {recordUsers} AS "RecordUsers"/*FIELDS*/
                /*PAGE_SOURCE*/
                {paging}
            )
            SELECT page.*, /*TOTAL_COUNT*//*VIEW_STATUS*/ CASE WHEN {siteRead} THEN 1 ELSE 0 END AS "SiteReadable"
            FROM site_access sa
            LEFT JOIN page ON 1 = 1
            /*COUNT_JOIN*/
            ORDER BY /*OUTER_ORDER*/;
            """;
        var contextGroups = sqlServer
            ? """CONCAT('[', STRING_AGG(CONVERT(varchar(max), m."GroupId"), ',') WITHIN GROUP (ORDER BY m."GroupId"), ']')"""
            : groups;
        var viewContext = $"""
            , view_context AS (
                SELECT t."SiteSettings", p."DeptId", (SELECT {contextGroups} FROM membership m) AS "Membership",
                    sa."PermissionMask" & {permissionLimit} AS "PermissionMask", {zone} AS "DatabaseTimeZone",
                    COALESCE(p."TimeZone", '') AS "UserTimeZone"
                FROM target t CROSS JOIN principal p CROSS JOIN site_access sa
                WHERE {siteRead}
            )
            """;
        var sameSettings = dbms switch
        {
            PleasanterDbms.PostgreSql => """c."SiteSettings" COLLATE "C" = @viewSettings""",
            PleasanterDbms.SqlServer => """
                CONVERT(varbinary(max), CONVERT(nvarchar(max), c."SiteSettings")) = CONVERT(varbinary(max), @viewSettings)
                AND DATALENGTH(CONVERT(nvarchar(max), c."SiteSettings")) = DATALENGTH(@viewSettings)
                """,
            _ => """CAST(c."SiteSettings" AS BINARY) = CAST(@viewSettings AS BINARY)"""
        };
        var sameGroups = dbms switch
        {
            PleasanterDbms.PostgreSql => """
                CAST(c."Membership" AS jsonb) @> CAST(@viewGroups AS jsonb)
                AND CAST(@viewGroups AS jsonb) @> CAST(c."Membership" AS jsonb)
                """,
            PleasanterDbms.SqlServer => """c."Membership" = @viewGroups""",
            _ => """JSON_CONTAINS(c."Membership", @viewGroups) AND JSON_CONTAINS(@viewGroups, c."Membership")"""
        };
        var viewGuard = $"""
            , view_current AS (
                SELECT 1 AS "Current"
                FROM view_context c
                WHERE {sameSettings} AND {sameGroups}
                    AND COALESCE(c."DeptId", 0) = @viewDept AND c."PermissionMask" = @viewMask
                    AND c."UserTimeZone" = @viewUserZone
            )
            """;
        var itemsJoin = $"""
            JOIN {qualifier}"Items" view_item ON view_item."ReferenceId" = r."{id}"
            """;
        var attachmentScope = $"""
            , attachment_context AS (
                SELECT b."BinaryId", t."SiteSettings", COALESCE(p."DeptId", 0) AS "DeptId",
                    (SELECT {contextGroups} FROM membership m) AS "Membership",
                    sa."PermissionMask" & {permissionLimit} AS "PermissionMask",
                    {recordUsers} AS "RecordUsers"/*ATTACHMENT_FIELDS*/
                FROM target t CROSS JOIN principal p CROSS JOIN site_access sa
                JOIN {qualifier}"{table}" r ON r."SiteId" = t."SiteId"
                JOIN {qualifier}"Binaries" b ON b."ReferenceId" = r."{id}"
                WHERE b."TenantId" = @tenant AND b."Guid" = @guid AND b."BinaryType" = 'Attachments'
                    AND {recordRead}
            )
            """;
        return new(authorization, page, source, cursor, countExpression, viewContext, viewGuard, itemsJoin,
            $"{qualifier}\"Binaries\"", $"r.\"{id}\"", qualifier, LinkAccess, attachmentScope);

        string LinkAccess(string siteParameters) => $"""
            , link_access AS (
                SELECT s."SiteId", s."ReferenceType", COALESCE(s."SiteSettings", '') AS "SiteSettings",
                    (SELECT {sitePermissions}
                     FROM {qualifier}"Permissions" a
                     WHERE a."ReferenceId" = permission_source."SiteId" AND {MatchesPrincipal()}
                    ) & {permissionLimit.Replace("t.\"LockedUser\"", "s.\"LockedUser\"", StringComparison.Ordinal)} AS "PermissionMask"
                FROM {qualifier}"Sites" s CROSS JOIN principal p
                LEFT JOIN {qualifier}"Sites" inherited ON inherited."TenantId" = s."TenantId"
                    AND inherited."SiteId" = s."InheritPermission"
                LEFT JOIN {qualifier}"Sites" permission_source ON permission_source."TenantId" = inherited."TenantId"
                    AND permission_source."SiteId" = inherited."InheritPermission"
                WHERE s."TenantId" = @tenant AND s."SiteId" IN ({siteParameters})
                    AND s."ReferenceType" IN ('Results', 'Issues')
            )
            """;
    }

    private static string MatchesPrincipal() => """
        (a."UserId" IN (p."UserId", -1) OR a."DeptId" = p."DeptId"
            OR a."GroupId" IN (SELECT g."GroupId" FROM membership g))
        """;
}
