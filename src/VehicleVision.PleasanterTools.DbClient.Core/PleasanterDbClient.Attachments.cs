using System.Data;

namespace VehicleVision.PleasanterTools.DbClient;

/// <summary>DB に保存された添付ファイルとそのメタデータ。</summary>
public sealed record PleasanterAttachment(Guid Guid, string FileName, long Size, string ContentType, ReadOnlyMemory<byte> Content);

public sealed partial class PleasanterDbClient
{
    /// <summary>許可済みサイト内の現行レコードから、閲覧できる添付項目の DB 内ファイルを取得する。</summary>
    /// <returns>ファイルが存在しない、対象外、または閲覧できない場合は null。</returns>
    public async Task<PleasanterAttachment?> ReadAttachmentAsync(
        PleasanterUser user, long siteId, Guid guid, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.TenantId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.UserId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(siteId);
        cancellationToken.ThrowIfCancellationRequested();
        if (guid == Guid.Empty || !sites.TryGetValue((user.TenantId, siteId), out var table))
        {
            return null;
        }

        if (System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException("DB 直結クライアントはアンビエントトランザクションの外で呼び出してください。");
        }

        var guidValue = guid.ToString("N").ToUpperInvariant();
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        var types = await GetColumnTypesAsync(connection, table, cancellationToken, requireReadAccess: true);
        var columns = types.Where(pair => ExtendedColumn.IsAttachment(pair.Key))
            .Select(pair => ExtendedColumn.FromAttachment(pair.Key))
            .Where(column => column.MatchesType(types[column.Name]))
            .ToArray();
        if (columns.Length == 0)
        {
            return null;
        }

        await using var contextCommand = connection.CreateCommand();
        contextCommand.CommandText = query.ForAttachmentContext(table, columns);
        AddScope(contextCommand, user, siteId);
        AddParameter(contextCommand, "@guid", DbType.String, guidValue);
        await using var context = await contextCommand.ExecuteReaderAsync(cancellationToken);
        if (!await context.ReadAsync(cancellationToken))
        {
            return null;
        }

        var binaryId = context.GetInt64(0);
        var settings = context.GetString(1);
        var department = context.GetInt32(2);
        var groups = context.GetString(3);
        var mask = Convert.ToInt64(context.GetValue(4));
        var roles = Convert.ToInt32(context.GetValue(5));
        var enabled = ExtendedColumn.ReadSettings(settings).Enabled;
        var access = new ColumnReadAccess(settings, user.UserId, department, groups, mask);
        ExtendedColumn? attachmentColumn = null;
        string? attachmentValue = null;
        for (var index = 0; index < columns.Length; index++)
        {
            var column = columns[index];
            var ordinal = index + 6;
            if (enabled.Contains(column.Name) && access.Allows(column.Name, (RecordUser)roles) && !context.IsDBNull(ordinal))
            {
                var value = context.GetString(ordinal);
                if (ExtendedColumn.ContainsCurrentAttachment(value, guid))
                {
                    attachmentColumn = column;
                    attachmentValue = value;
                    break;
                }
            }
        }
        if (attachmentColumn is null || await context.ReadAsync(cancellationToken))
        {
            return null;
        }

        await context.DisposeAsync();
        await using var command = connection.CreateCommand();
        // レコード権限と項目の判定条件を同じ SELECT で再確認してから本体を取得する。
        command.CommandText = query.ForAttachment(table, attachmentColumn);
        AddScope(command, user, siteId);
        AddParameter(command, "@guid", DbType.String, guidValue);
        AddParameter(command, "@binary", DbType.Int64, binaryId);
        AddParameter(command, "@settings", DbType.String, settings);
        AddParameter(command, "@dept", DbType.Int32, department);
        AddParameter(command, "@groups", DbType.String, groups);
        AddParameter(command, "@mask", DbType.Int64, mask);
        AddParameter(command, "@roles", DbType.Int32, roles);
        AddParameter(command, "@attachment", DbType.String, attachmentValue!);

        await using var file = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        if (!await file.ReadAsync(cancellationToken))
        {
            return null;
        }

        var fileName = file.IsDBNull(0) ? "" : file.GetString(0);
        var size = file.IsDBNull(1) ? 0 : file.GetInt64(1);
        var contentType = file.IsDBNull(2) ? "" : file.GetString(2);
        var content = await file.GetFieldValueAsync<byte[]>(3, cancellationToken);
        return new(guid, fileName, size, contentType, content);
    }
}
