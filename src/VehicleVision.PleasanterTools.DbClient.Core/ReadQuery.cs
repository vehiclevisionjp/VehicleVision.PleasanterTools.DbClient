namespace VehicleVision.PleasanterTools.DbClient;

internal sealed class ReadQuery
{
    private readonly string issues;
    private readonly string results;
    private readonly string issueById;
    private readonly string resultById;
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
            || schema.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.'))))
        {
            throw new ArgumentException("スキーマ名には英数字、アンダースコア、ドットを指定してください。", nameof(schema));
        }

        Schema = schema;
        mysql = dbms == PleasanterDbms.MySql;
        issues = Build(dbms, schema, "Issues", "IssueId", readDatabaseTimeZone, individual: false);
        results = Build(dbms, schema, "Results", "ResultId", readDatabaseTimeZone, individual: false);
        issueById = Build(dbms, schema, "Issues", "IssueId", readDatabaseTimeZone, individual: true);
        resultById = Build(dbms, schema, "Results", "ResultId", readDatabaseTimeZone, individual: true);
    }

    public string For(PleasanterTable table, IReadOnlyList<ExtendedColumn>? fields = null)
        => For(table, fields, individual: false);

    public string ForRecord(PleasanterTable table, IReadOnlyList<ExtendedColumn> fields)
        => For(table, fields, individual: true);

    private string For(PleasanterTable table, IReadOnlyList<ExtendedColumn>? fields, bool individual)
    {
        var template = table switch
        {
            PleasanterTable.Issues => individual ? issueById : issues,
            PleasanterTable.Results => individual ? resultById : results,
            _ => throw new ArgumentOutOfRangeException(nameof(table))
        };
        var projection = fields is { Count: > 0 }
            ? ", " + string.Join(", ", fields.Select(field => $"r.\"{field.Name}\""))
            : "";
        var sql = template.Replace("/*FIELDS*/", projection, StringComparison.Ordinal);
        return mysql ? sql.Replace('"', '`') : sql;
    }

    private static string Build(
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
        var scope = individual ? $"""
            r."{id}" = @record AND ({siteRead} OR EXISTS (
                SELECT 1 FROM {qualifier}"Permissions" a
                WHERE a."ReferenceId" = r."{id}"
                    AND (a."PermissionType" & 1) = 1 AND {MatchesPrincipal()}
            ))
            """ : $"""r."{id}" > @after AND {siteRead}""";
        var paging = individual ? "" : $"""
            ORDER BY r."{id}"
            {(sqlServer ? "OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY" : "LIMIT @take OFFSET @offset")}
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
            ), page AS (
                SELECT r."{id}" AS "RecordId", r."Title", r."CreatedTime", r."UpdatedTime",
                    p."TimeZone", {zone} AS "DatabaseTimeZone", t."SiteSettings", p."DeptId",
                    (SELECT {groups} FROM membership m) AS "Membership",
                    sa."PermissionMask" & {permissionLimit} AS "ColumnPermissionMask",
                    CASE WHEN r."Manager" = @user THEN {(int)RecordUser.Manager} ELSE 0 END
                        + CASE WHEN r."Owner" = @user THEN {(int)RecordUser.Owner} ELSE 0 END
                        + CASE WHEN r."Creator" = @user THEN {(int)RecordUser.Creator} ELSE 0 END
                        + CASE WHEN r."Updator" = @user THEN {(int)RecordUser.Updator} ELSE 0 END AS "RecordUsers"/*FIELDS*/
                FROM target t
                CROSS JOIN principal p
                CROSS JOIN site_access sa
                JOIN {qualifier}"{table}" r ON r."SiteId" = t."SiteId"
                WHERE {scope}
                {paging}
            )
            SELECT page.*, CASE WHEN {siteRead} THEN 1 ELSE 0 END AS "SiteReadable"
            FROM site_access sa
            LEFT JOIN page ON 1 = 1
            ORDER BY page."RecordId";
            """;
    }

    private static string MatchesPrincipal() => """
        (a."UserId" IN (p."UserId", -1) OR a."DeptId" = p."DeptId"
            OR a."GroupId" IN (SELECT g."GroupId" FROM membership g))
        """;
}
