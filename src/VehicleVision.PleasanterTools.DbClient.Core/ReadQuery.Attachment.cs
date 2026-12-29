namespace VehicleVision.PleasanterTools.DbClient;

internal sealed partial class ReadQuery
{
    public string ColumnReadPermissionFilter => dbms == PleasanterDbms.SqlServer
        ? " AND HAS_PERMS_BY_NAME(QUOTENAME(TABLE_SCHEMA) + '.' + QUOTENAME(TABLE_NAME), 'OBJECT', 'SELECT', COLUMN_NAME, 'COLUMN') = 1"
        : "";

    public string ForAttachmentContext(PleasanterTable table, IReadOnlyList<ExtendedColumn> columns)
        => RenderAttachment(table, columns, "SELECT * FROM attachment_context;");

    public string ForAttachment(PleasanterTable table, ExtendedColumn column)
    {
        var template = Select(table, individual: true);
        var attachment = $"""c."{column.Name}" """;
        var sameGroups = dbms switch
        {
            PleasanterDbms.PostgreSql => """
                CAST(c."Membership" AS jsonb) @> CAST(@groups AS jsonb)
                AND CAST(@groups AS jsonb) @> CAST(c."Membership" AS jsonb)
                """,
            PleasanterDbms.MySql => """JSON_CONTAINS(c."Membership", @groups) AND JSON_CONTAINS(@groups, c."Membership")""",
            _ => """c."Membership" = @groups"""
        };

        return RenderAttachment(table, [column], $"""
            SELECT b."FileName", b."Size", b."ContentType", b."Bin"
            FROM attachment_context c
            JOIN {template.AttachmentTable} b ON b."BinaryId" = c."BinaryId"
            WHERE c."BinaryId" = @binary AND b."Bin" IS NOT NULL
                AND c."DeptId" = @dept AND c."PermissionMask" = @mask AND c."RecordUsers" = @roles
                AND {SameText("""c."SiteSettings" """, "@settings")}
                AND {sameGroups}
                AND {SameText(attachment, "@attachment")}
                AND 1 = (SELECT COUNT(*) FROM attachment_context);
            """);
    }

    private string RenderAttachment(PleasanterTable table, IReadOnlyList<ExtendedColumn> columns, string select)
    {
        var template = Select(table, individual: true);
        var projection = string.Concat(columns.Select(column => $", {column.SqlProjection}"));
        var scope = template.AttachmentScope.Replace("/*ATTACHMENT_FIELDS*/", projection, StringComparison.Ordinal);
        return Quote(template.Authorization + scope + select);
    }

    private string SameText(string field, string parameter) => dbms switch
    {
        PleasanterDbms.PostgreSql => $"""{field} COLLATE "C" = {parameter}""",
        PleasanterDbms.SqlServer => $"""
            CONVERT(varbinary(max), CONVERT(nvarchar(max), {field})) = CONVERT(varbinary(max), {parameter})
            AND DATALENGTH(CONVERT(nvarchar(max), {field})) = DATALENGTH({parameter})
            """,
        _ => $"CAST({field} AS BINARY) = CAST({parameter} AS BINARY)"
    };
}
