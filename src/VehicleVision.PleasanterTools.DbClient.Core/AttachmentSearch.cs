namespace VehicleVision.PleasanterTools.DbClient;

internal sealed class AttachmentSearch
{
    private static readonly (RecordUser Role, string Column)[] RecordRoles =
    [
        (RecordUser.Manager, "Manager"),
        (RecordUser.Owner, "Owner"),
        (RecordUser.Creator, "Creator"),
        (RecordUser.Updator, "Updator")
    ];

    private readonly PleasanterDbms dbms;
    private readonly string allowedAttachments;

    private AttachmentSearch(PleasanterDbms dbms, IReadOnlyList<ExtendedColumn> columns, string allowedAttachments)
    {
        this.dbms = dbms;
        Columns = columns;
        this.allowedAttachments = allowedAttachments;
    }

    public IReadOnlyList<ExtendedColumn> Columns { get; }

    public static AttachmentSearch? Create(PleasanterDbms dbms, IEnumerable<string> columnNames, ColumnReadAccess access)
    {
        if (dbms is not (PleasanterDbms.PostgreSql or PleasanterDbms.SqlServer))
        {
            return null;
        }

        var columns = new List<ExtendedColumn>();
        var permitted = new List<string>();
        foreach (var column in columnNames.Where(ExtendedColumn.IsAttachment).Distinct().Order(StringComparer.Ordinal))
        {
            var allRecords = access.Allows(column, RecordUser.None);
            var roles = RecordRoles.Where(role => access.Allows(column, role.Role)).ToArray();
            if (!allRecords && roles.Length == 0)
            {
                continue;
            }
            var linked = ContainsFile(dbms, column);
            if (!allRecords)
            {
                var ownerMatch = string.Join(" OR ", roles.Select(role => $"""r."{role.Column}" = @user"""));
                linked = $"(({ownerMatch}) AND {linked})";
            }
            permitted.Add(linked);
            columns.Add(ExtendedColumn.FromAttachment(column));
        }

        return columns.Count == 0 ? null : new(dbms, columns.AsReadOnly(), string.Join(" OR ", permitted));
    }

    public string Match(string parameter)
    {
        var match = dbms == PleasanterDbms.PostgreSql
            ? $"""encode(view_file."Bin", 'escape') %> {parameter}"""
            : $"""CONTAINS(view_file."Bin", {parameter})""";
        return $"""
            EXISTS (
                SELECT 1 FROM /*ATTACHMENT_TABLE*/ view_file
                WHERE view_file."ReferenceId" = view_item."ReferenceId"
                    AND view_file."TenantId" = @tenant
                    AND view_file."BinaryType" = 'Attachments'
                    AND ({allowedAttachments})
                    AND {match}
            )
            """;
    }

    private static string ContainsFile(PleasanterDbms dbms, string column)
    {
        if (dbms == PleasanterDbms.PostgreSql)
        {
            var stored = $"""CAST(NULLIF(btrim(r."{column}"), '') AS jsonb)""";
            return $"""
                EXISTS (
                    SELECT 1 FROM jsonb_array_elements(
                        CASE WHEN jsonb_typeof({stored}) = 'array' THEN {stored} ELSE '[]'::jsonb END
                    ) AS attachment(value)
                    WHERE attachment.value ->> 'Guid' = view_file."Guid"
                        AND COALESCE(attachment.value ->> 'Deleted', 'false') = 'false'
                )
                """;
        }

        var source = $"""CONVERT(nvarchar(max), r."{column}")""";
        return $"""
            EXISTS (
                SELECT 1 FROM OPENJSON(
                    CASE WHEN ISJSON({source}) = 1 AND LEFT(LTRIM({source}), 1) = '['
                        THEN {source} ELSE N'[]' END
                ) WITH ("FileGuid" nvarchar(max) '$.Guid', "Deleted" bit '$.Deleted') AS attachment
                WHERE attachment."FileGuid" COLLATE Latin1_General_100_BIN2 = view_file."Guid"
                    AND DATALENGTH(attachment."FileGuid") = DATALENGTH(CONVERT(nvarchar(max), view_file."Guid"))
                    AND COALESCE(attachment."Deleted", 0) = 0
            )
            """;
    }
}
