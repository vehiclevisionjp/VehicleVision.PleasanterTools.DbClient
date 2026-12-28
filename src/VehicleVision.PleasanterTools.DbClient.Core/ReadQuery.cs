namespace VehicleVision.PleasanterTools.DbClient;

internal sealed class ReadQuery
{
    private readonly string issues;
    private readonly string results;
    private readonly bool mysql;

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
            || schema.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
        {
            throw new ArgumentException("スキーマ名には英数字とアンダースコアを指定してください。", nameof(schema));
        }

        Schema = schema;
        mysql = dbms == PleasanterDbms.MySql;
        issues = Build(dbms, schema, "Issues", "IssueId", readDatabaseTimeZone);
        results = Build(dbms, schema, "Results", "ResultId", readDatabaseTimeZone);
    }

    public string For(PleasanterTable table, IReadOnlyList<ExtendedColumn>? fields = null)
    {
        var template = table switch
        {
            PleasanterTable.Issues => issues,
            PleasanterTable.Results => results,
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
        var projection = fields is { Count: > 0 }
            ? ", t.\"SiteSettings\", " + string.Join(", ", fields.Select(field => $"r.\"{field.Name}\""))
            : "";
        var sql = template.Replace("/*FIELDS*/", projection, StringComparison.Ordinal);
        return mysql ? sql.Replace('"', '`') : sql;
    }

    private static string Build(PleasanterDbms dbms, string? schema, string table, string id, bool readDatabaseTimeZone)
    {
        var pg = dbms == PleasanterDbms.PostgreSql;
        var sqlServer = dbms == PleasanterDbms.SqlServer;
        var qualifier = schema is null ? "" : $"\"{schema}\".";
        var prefix = sqlServer ? """
            SET QUOTED_IDENTIFIER ON;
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
        const string restrictedSettings = "'readcolumnaccesscontrols', 'serverscripts', 'integratedsites'";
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

        return $"""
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
                SELECT s."SiteId", inherited."SiteId" AS "PermissionSiteId", s."SiteSettings"
                FROM {qualifier}"Sites" s
                LEFT JOIN {qualifier}"Sites" inherited ON inherited."TenantId" = s."TenantId"
                    AND inherited."SiteId" = s."InheritPermission"
                WHERE s."TenantId" = @tenant AND s."SiteId" = @site AND s."ReferenceType" = '{table}'
                    AND {supportedSite}
            )
            SELECT {(sqlServer ? "TOP (@take)" : "")} r."{id}", r."Title", r."CreatedTime", r."UpdatedTime", p."TimeZone", {zone}/*FIELDS*/
            FROM target t
            CROSS JOIN principal p
            JOIN {qualifier}"{table}" r ON r."SiteId" = t."SiteId"
            WHERE r."{id}" > @after
                AND (EXISTS (
                    SELECT 1 FROM {qualifier}"Permissions" a
                    WHERE a."ReferenceId" = t."PermissionSiteId"
                        AND {HasReadPermission()}
                ) OR EXISTS (
                    SELECT 1 FROM {qualifier}"Permissions" a
                    WHERE a."ReferenceId" = r."{id}"
                        AND {HasReadPermission()}
                ))
            ORDER BY r."{id}"
            {(sqlServer ? "" : "LIMIT @take")};
            """;
    }

    private static string HasReadPermission() => """
        (a."PermissionType" & 1) = 1
        AND (a."UserId" IN (p."UserId", -1) OR a."DeptId" = p."DeptId"
            OR a."GroupId" IN (SELECT g."GroupId" FROM membership g))
        """;
}
