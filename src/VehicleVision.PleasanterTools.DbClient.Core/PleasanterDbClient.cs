using System.Data;
using System.Data.Common;

namespace VehicleVision.PleasanterTools.DbClient;

public enum PleasanterDbms { PostgreSql, SqlServer }

public enum PleasanterTable { Issues, Results }

public enum PleasanterTimeZone { User, Database }

/// <summary>サーバー側で本人確認を済ませた、接続先 Pleasanter の利用者。</summary>
public readonly record struct PleasanterUser(int TenantId, int UserId);

/// <summary>サーバー側の設定で DB 直結を許可したサイト。</summary>
public readonly record struct PleasanterSite(int TenantId, long SiteId, PleasanterTable Table);

public sealed record PleasanterRecord(long Id, string? Title, DateTimeOffset CreatedTime, DateTimeOffset UpdatedTime);

public sealed record PleasanterPage(IReadOnlyList<PleasanterRecord> Records, long? NextAfterId);

/// <summary>Pleasanter の通常テーブルを読み取り専用で参照する。</summary>
/// <param name="dbms">接続先の種類。</param>
/// <param name="createConnection">開いていない読み取り専用接続を毎回生成する関数。</param>
/// <param name="allowedSites">アプリの管理者が DB 直結を許可したサイト。</param>
/// <param name="schema">省略時は PostgreSQL で public、SQL Server で dbo。</param>
/// <param name="databaseTimeZone">DB のタイムゾーンを明示する場合に指定する。省略時は DB から取得する。</param>
/// <param name="storedTimeZone">保存時刻のタイムゾーンが DB のタイムゾーンと異なる場合に指定する。</param>
public sealed class PleasanterDbClient(
    PleasanterDbms dbms,
    Func<DbConnection> createConnection,
    IEnumerable<PleasanterSite> allowedSites,
    string? schema = null,
    TimeZoneInfo? databaseTimeZone = null,
    TimeZoneInfo? storedTimeZone = null)
{
    private readonly Func<DbConnection> createConnection = createConnection
        ?? throw new ArgumentNullException(nameof(createConnection));

    private readonly Dictionary<(int TenantId, long SiteId), PleasanterTable> sites = allowedSites
        .ToDictionary(site => (site.TenantId, site.SiteId), site => site.Table);

    private readonly ReadQuery query = new(dbms, schema, readDatabaseTimeZone: databaseTimeZone is null);

    /// <summary>閲覧可能なレコードの次のページを取得する。</summary>
    public async Task<PleasanterPage> ReadPageAsync(
        PleasanterUser user,
        long siteId,
        long afterId = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.TenantId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.UserId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(siteId);
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 1000);
        if (timeZone is not (PleasanterTimeZone.User or PleasanterTimeZone.Database))
        {
            throw new ArgumentOutOfRangeException(nameof(timeZone));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!sites.TryGetValue((user.TenantId, siteId), out var table))
        {
            return new([], null);
        }

        if (System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException("DB 直結クライアントはアンビエントトランザクションの外で呼び出してください。");
        }

        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = query.For(table);
        AddParameter(command, "@tenant", DbType.Int32, user.TenantId);
        AddParameter(command, "@user", DbType.Int32, user.UserId);
        AddParameter(command, "@site", DbType.Int64, siteId);
        AddParameter(command, "@after", DbType.Int64, afterId);
        AddParameter(command, "@take", DbType.Int32, pageSize + 1);

        var records = new List<PleasanterRecord>(pageSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        RecordTimeConverter? timeConverter = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (records.Count == pageSize)
            {
                return new(records.AsReadOnly(), records[^1].Id);
            }

            timeConverter ??= new(
                databaseTimeZone ?? TimeZoneInfo.FindSystemTimeZoneById(reader.GetString(5)),
                storedTimeZone,
                timeZone == PleasanterTimeZone.User && !reader.IsDBNull(4) ? reader.GetString(4) : null);
            records.Add(new(
                reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                timeConverter.Convert(reader.GetDateTime(2)), timeConverter.Convert(reader.GetDateTime(3))));
        }

        return new(records.AsReadOnly(), null);
    }

    private static void AddParameter(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
