using System.Collections.Concurrent;
using System.Data;
using System.Text.Json.Serialization;

namespace VehicleVision.PleasanterTools.DbClient;

public enum PleasanterHistoryMode { History, NormalAndHistory }

/// <summary>レコードの版とその版で閲覧できる項目。</summary>
public sealed record PleasanterRecordVersion(
    PleasanterRecord Record,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Version,
    bool IsCurrent);

public sealed record PleasanterHistoryPage(IReadOnlyList<PleasanterRecordVersion> Versions, long? NextOffset)
{
    public PleasanterPageStatus Status { get; init; } = PleasanterPageStatus.Ok;
}

public sealed partial class PleasanterDbClient
{
    private static readonly PleasanterHistoryPage HistoryNotFound = new([], null) { Status = PleasanterPageStatus.NotFound };
    private readonly ConcurrentDictionary<PleasanterTable, Dictionary<string, string>> historyColumnTypes = new();

    /// <summary>サイトで閲覧できる現行レコードに紐づく変更履歴を取得する。</summary>
    public Task<PleasanterHistoryPage> ReadHistoryAsync(
        PleasanterUser user,
        long siteId,
        PleasanterHistoryMode mode = PleasanterHistoryMode.History,
        long offset = 0,
        IReadOnlyCollection<string>? columns = null,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadHistoryCoreAsync(user, siteId, null, mode, offset, columns ?? [], pageSize, timeZone, cancellationToken);

    /// <summary>閲覧できる現行レコードを指定し、そのレコードの変更履歴を取得する。</summary>
    public Task<PleasanterHistoryPage> ReadRecordHistoryAsync(
        PleasanterUser user,
        long siteId,
        long recordId,
        PleasanterHistoryMode mode = PleasanterHistoryMode.History,
        long offset = 0,
        IReadOnlyCollection<string>? columns = null,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordId);
        return ReadHistoryCoreAsync(user, siteId, recordId, mode, offset, columns ?? [], pageSize, timeZone, cancellationToken);
    }

    private async Task<PleasanterHistoryPage> ReadHistoryCoreAsync(
        PleasanterUser user, long siteId, long? recordId, PleasanterHistoryMode mode, long offset,
        IReadOnlyCollection<string> columns, int pageSize, PleasanterTimeZone timeZone, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.TenantId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.UserId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(siteId);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 1000);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, long.MaxValue - pageSize);
        if (mode is not (PleasanterHistoryMode.History or PleasanterHistoryMode.NormalAndHistory))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
        if (timeZone is not (PleasanterTimeZone.User or PleasanterTimeZone.Database))
        {
            throw new ArgumentOutOfRangeException(nameof(timeZone));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!sites.TryGetValue((user.TenantId, siteId), out var table))
        {
            return HistoryNotFound;
        }
        if (System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException("DB 直結クライアントはアンビエントトランザクションの外で呼び出してください。");
        }

        var fields = columns.Distinct(StringComparer.Ordinal).Select(ExtendedColumn.Parse).ToArray();
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        if (fields.Length > 0)
        {
            var types = await GetColumnTypesAsync(connection, table, cancellationToken, history: true);
            var currentTypes = mode == PleasanterHistoryMode.NormalAndHistory
                ? await GetColumnTypesAsync(connection, table, cancellationToken) : null;
            foreach (var field in fields)
            {
                if (!Matches(types, field) || (currentTypes is not null && !Matches(currentTypes, field)))
                {
                    throw new ArgumentException($"履歴取得に対応する型の列が見つかりません: {field.Name}", nameof(columns));
                }
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText = query.ForHistory(table, fields, recordId.HasValue, mode);
        AddScope(command, user, siteId);
        if (recordId is long id)
        {
            AddParameter(command, "@record", DbType.Int64, id);
        }
        AddParameter(command, "@offset", DbType.Int64, offset);
        AddParameter(command, "@take", DbType.Int32, pageSize + 1);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var versions = new List<PleasanterRecordVersion>(pageSize);
        RecordTimeConverter? times = null;
        ColumnReadAccess? access = null;
        ExtendedColumn.SiteColumns? siteColumns = null;
        var idColumn = table == PleasanterTable.Issues ? "IssueId" : "ResultId";
        var currentRolesOrdinal = 11 + fields.Length;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0))
            {
                return Convert.ToInt32(reader.GetValue(reader.FieldCount - 1)) == 0
                    ? HistoryNotFound : new([], null);
            }
            if (versions.Count == pageSize)
            {
                return new(versions.AsReadOnly(), offset + pageSize);
            }
            if (access is null)
            {
                var settings = reader.GetString(6);
                access = new(settings, user.UserId, reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                    reader.GetString(8), Convert.ToInt64(reader.GetValue(9)));
                times = GetRecordTimeConverter(reader, timeZone);
                if (fields.Length > 0)
                {
                    siteColumns = ExtendedColumn.ReadSettings(settings);
                }
            }

            var roles = (RecordUser)Convert.ToInt32(reader.GetValue(10));
            var currentRoles = (RecordUser)Convert.ToInt32(reader.GetValue(currentRolesOrdinal));
            var record = ProjectRecord(reader, idColumn, fields, siteColumns, times!, access, currentRecordUsers: currentRoles);
            var version = access.Allows("Ver", roles, currentRoles) ? reader.GetInt32(currentRolesOrdinal + 1) : (int?)null;
            versions.Add(new(record, version, Convert.ToInt32(reader.GetValue(currentRolesOrdinal + 2)) == 1));
        }

        return new(versions.AsReadOnly(), null);

        static bool Matches(Dictionary<string, string> types, ExtendedColumn field)
            => types.TryGetValue(field.Name, out var type) && field.MatchesType(type);
    }
}
