using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Text.Json.Serialization;

namespace VehicleVision.PleasanterTools.DbClient;

public enum PleasanterDbms { PostgreSql, SqlServer, MySql }

public enum PleasanterTable { Issues, Results }

public enum PleasanterTimeZone { User, Database }
public enum PleasanterPageStatus { Ok, NotFound }

/// <summary>サーバー側で本人確認を済ませた、接続先 Pleasanter の利用者。</summary>
public readonly record struct PleasanterUser(int TenantId, int UserId);

/// <summary>サーバー側の設定で DB 直結を許可したサイト。</summary>
public readonly record struct PleasanterSite(int TenantId, long SiteId, PleasanterTable Table);

public sealed record PleasanterRecord(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CreatedTime,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? UpdatedTime)
{
    private static readonly IReadOnlyDictionary<string, object?> EmptyFields =
        new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>());

    public IReadOnlyDictionary<string, object?> Fields { get; init; } = EmptyFields;

    /// <summary>表示形式を指定した取得で返す、閲覧権限を適用済みの列。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, object?>? ApiData { get; init; }
}

public sealed record PleasanterPage(IReadOnlyList<PleasanterRecord> Records, long? NextAfterId)
{
    public long? NextOffset { get; init; }
    public PleasanterPageStatus Status { get; init; } = PleasanterPageStatus.Ok;

    /// <summary>権限とフィルタを適用した一覧全体の件数。件数を要求していない場合や一覧を取得できない場合は null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TotalCount { get; init; }
}

/// <summary>保存済みビューの簡易フィルタに使う Pleasanter General.json の値。</summary>
public sealed record PleasanterQuickFilterOptions
{
    public int CompletionCode { get; init; } = 900;
    public int NearCompletionTimeBeforeDays { get; init; } = 7;
    public int NearCompletionTimeAfterDays { get; init; } = 7;
}

/// <summary>Pleasanter の通常テーブルを読み取り専用で参照する。</summary>
/// <param name="dbms">接続先の種類。</param>
/// <param name="createConnection">開いていない読み取り専用接続を毎回生成する関数。</param>
/// <param name="allowedSites">アプリの管理者が DB 直結を許可したサイト。</param>
/// <param name="schema">省略時は PostgreSQL で public、SQL Server で dbo、MySQL で接続の既定データベース。</param>
/// <param name="databaseTimeZone">DB のタイムゾーンを明示する場合に指定する。省略時は DB から取得する。</param>
/// <param name="storedTimeZone">保存時刻のタイムゾーンが DB のタイムゾーンと異なる場合に指定する。</param>
public sealed partial class PleasanterDbClient(
    PleasanterDbms dbms,
    Func<DbConnection> createConnection,
    IEnumerable<PleasanterSite> allowedSites,
    string? schema = null,
    TimeZoneInfo? databaseTimeZone = null,
    TimeZoneInfo? storedTimeZone = null)
{
    private static readonly PleasanterPage NotFound = new([], null) { Status = PleasanterPageStatus.NotFound };

    private readonly Func<DbConnection> createConnection = createConnection
        ?? throw new ArgumentNullException(nameof(createConnection));

    private readonly Dictionary<(int TenantId, long SiteId), PleasanterTable> sites = allowedSites
        .ToDictionary(site => (site.TenantId, site.SiteId), site => site.Table);

    private readonly ReadQuery query = new(dbms, schema, readDatabaseTimeZone: databaseTimeZone is null);
    private readonly ConcurrentDictionary<PleasanterTable, Dictionary<string, string>> columnTypes = new();
    private readonly ConcurrentDictionary<PleasanterTable, Dictionary<string, string>> readableColumnTypes = new();
    private int relativeDateMinimumTimeMilliseconds = 3;

    /// <summary>保存済みビューの全文検索に添付本文を含める。Pleasanter の SearchDocuments と合わせる。</summary>
    public bool SearchDocuments { get; init; }

    /// <summary>保存済みビューのリンク項目に、閲覧可能なリンク先の表示名を使う。</summary>
    public bool DisplayLinkTitles { get; init; }

    /// <summary>Pleasanter の完了コードと「期限が近い」の既定日数を変更した環境で指定する。</summary>
    public PleasanterQuickFilterOptions QuickFilterOptions { get; init; } = new();

    /// <summary>保存済みビューの相対日付に適用する Pleasanter の Rds.MinimumTime。既定値は 3 ミリ秒。</summary>
    public int RelativeDateMinimumTimeMilliseconds
    {
        get => relativeDateMinimumTimeMilliseconds;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            relativeDateMinimumTimeMilliseconds = value;
        }
    }

    /// <summary>閲覧可能なレコードの次のページを取得する。</summary>
    public Task<PleasanterPage> ReadPageAsync(
        PleasanterUser user,
        long siteId,
        long afterId = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadPageAsync(user, siteId, [], afterId, pageSize, timeZone, cancellationToken);

    /// <summary>指定した追加項目と共に、閲覧可能なレコードの次のページを取得する。</summary>
    public Task<PleasanterPage> ReadPageAsync(
        PleasanterUser user,
        long siteId,
        IReadOnlyCollection<string> columns,
        long afterId = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadPageAsync(user, siteId, columns, false, afterId, pageSize, timeZone, cancellationToken);

    /// <summary>閲覧可能なレコードの次のページを取得し、指定に応じて一覧全体の件数を返す。</summary>
    public Task<PleasanterPage> ReadPageAsync(
        PleasanterUser user,
        long siteId,
        bool includeTotalCount,
        long afterId = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadPageAsync(user, siteId, [], includeTotalCount, afterId, pageSize, timeZone, cancellationToken);

    /// <summary>指定した追加項目と次のページを取得し、指定に応じて一覧全体の件数を返す。</summary>
    public Task<PleasanterPage> ReadPageAsync(
        PleasanterUser user,
        long siteId,
        IReadOnlyCollection<string> columns,
        bool includeTotalCount,
        long afterId = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadAsync(user, siteId, columns, null, afterId, null, pageSize, timeZone, cancellationToken,
            includeTotalCount: includeTotalCount);

    /// <summary>レコード ID に読取り制御がある場合も、ID を使用せずに続きのページを取得する。</summary>
    public Task<PleasanterPage> ReadPageAtOffsetAsync(
        PleasanterUser user,
        long siteId,
        long offset,
        IReadOnlyCollection<string>? columns = null,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadPageAtOffsetAsync(user, siteId, offset, false, columns, pageSize, timeZone, cancellationToken);

    /// <summary>オフセットで次のページを取得し、指定に応じて一覧全体の件数を返す。</summary>
    public Task<PleasanterPage> ReadPageAtOffsetAsync(
        PleasanterUser user,
        long siteId,
        long offset,
        bool includeTotalCount,
        IReadOnlyCollection<string>? columns = null,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadAsync(user, siteId, columns ?? [], null, 0, offset, pageSize, timeZone, cancellationToken,
            includeTotalCount: includeTotalCount);

    /// <summary>列フィルタと並び順を指定して一覧を取得する。続きは同じ条件と NextOffset を指定する。</summary>
    public Task<PleasanterPage> ReadViewAsync(
        PleasanterUser user,
        long siteId,
        PleasanterView view,
        long offset = 0,
        IReadOnlyCollection<string>? columns = null,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadViewAsync(user, siteId, view, false, offset, columns, pageSize, timeZone, cancellationToken);

    /// <summary>列フィルタと並び順を指定し、指定に応じて絞り込み後の件数を返す。</summary>
    public Task<PleasanterPage> ReadViewAsync(
        PleasanterUser user,
        long siteId,
        PleasanterView view,
        bool includeTotalCount,
        long offset = 0,
        IReadOnlyCollection<string>? columns = null,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(view);
        return ReadAsync(user, siteId, columns ?? [], null, 0, offset, pageSize, timeZone, cancellationToken,
            view, includeTotalCount: includeTotalCount);
    }

    /// <summary>標準 API の View JSON に含まれる一覧条件を指定してページを取得する。</summary>
    public Task<PleasanterPage> ReadViewJsonAsync(
        PleasanterUser user,
        long siteId,
        string viewJson,
        int? savedViewId = null,
        long offset = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        bool includeTotalCount = false,
        CancellationToken cancellationToken = default)
    {
        if (savedViewId is int id)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id, nameof(savedViewId));
        }
        return ReadAsync(user, siteId, [], null, 0, offset, pageSize, timeZone, cancellationToken,
            savedViewId: savedViewId, includeTotalCount: includeTotalCount, requestedView: RequestedView.Parse(viewJson));
    }

    /// <summary>サイトに保存されたビューの列条件、並び順と一覧項目でページを取得する。</summary>
    public Task<PleasanterPage> ReadSavedViewAsync(
        PleasanterUser user,
        long siteId,
        int viewId,
        long offset = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default) =>
        ReadSavedViewAsync(user, siteId, viewId, false, offset, pageSize, timeZone, cancellationToken);

    /// <summary>保存済みビューのページを取得し、指定に応じて絞り込み後の件数を返す。</summary>
    public Task<PleasanterPage> ReadSavedViewAsync(
        PleasanterUser user,
        long siteId,
        int viewId,
        bool includeTotalCount,
        long offset = 0,
        int pageSize = 100,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(viewId);
        return ReadAsync(user, siteId, [], null, 0, offset, pageSize, timeZone, cancellationToken,
            savedViewId: viewId, includeTotalCount: includeTotalCount);
    }

    /// <summary>指定されたレコードを取得する。レコードが存在しないか閲覧できない場合は null を返す。</summary>
    public async Task<PleasanterRecord?> ReadRecordAsync(
        PleasanterUser user,
        long siteId,
        long recordId,
        IReadOnlyCollection<string>? columns = null,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordId);
        var result = await ReadAsync(user, siteId, columns ?? [], recordId, 0, null, 1, timeZone, cancellationToken);
        return result.Records.Count == 0 ? null : result.Records[0];
    }

    private async Task<PleasanterPage> ReadAsync(
        PleasanterUser user,
        long siteId,
        IReadOnlyCollection<string> columns,
        long? recordId,
        long afterId,
        long? offset,
        int pageSize,
        PleasanterTimeZone timeZone,
        CancellationToken cancellationToken,
        PleasanterView? view = null,
        int? savedViewId = null,
        bool includeTotalCount = false,
        PleasanterResponseOptions? response = null,
        RequestedView? requestedView = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.TenantId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(user.UserId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(siteId);
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 1000);
        var rowsToSkip = offset.GetValueOrDefault();
        ArgumentOutOfRangeException.ThrowIfNegative(rowsToSkip);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rowsToSkip, long.MaxValue - pageSize);
        ArgumentNullException.ThrowIfNull(columns);
        if (timeZone is not (PleasanterTimeZone.User or PleasanterTimeZone.Database))
        {
            throw new ArgumentOutOfRangeException(nameof(timeZone));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!sites.TryGetValue((user.TenantId, siteId), out var table))
        {
            return NotFound;
        }

        if (System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException("DB 直結クライアントはアンビエントトランザクションの外で呼び出してください。");
        }

        var idColumn = table == PleasanterTable.Issues ? "IssueId" : "ResultId";
        var fields = response is null
            ? columns.Distinct(StringComparer.Ordinal).Select(ExtendedColumn.Parse).ToArray()
            : savedViewId.HasValue ? [] : columns.Distinct(StringComparer.Ordinal)
                .Where(name => name != idColumn && name is not ("Title" or "CreatedTime" or "UpdatedTime"))
                .Select(name => ExtendedColumn.ParseGridColumn(table, name)).ToArray();
        var viewQuery = view is null ? null : new ViewQuery(dbms, table, view);
        SavedView? savedView = null;
        await using var connection = createConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        if (viewQuery is not null || savedViewId.HasValue || requestedView is not null)
        {
            await using var contextCommand = connection.CreateCommand();
            contextCommand.CommandText = query.ForViewContext(table);
            AddScope(contextCommand, user, siteId);
            await using var context = await contextCommand.ExecuteReaderAsync(cancellationToken);
            if (!await context.ReadAsync(cancellationToken))
            {
                return NotFound;
            }
            var settings = context.GetString(0);
            var department = context.IsDBNull(1) ? 0 : context.GetInt32(1);
            var groups = context.GetString(2);
            var mask = Convert.ToInt64(context.GetValue(3));
            var databaseZone = context.IsDBNull(4) ? "" : context.GetString(4);
            var userZone = context.GetString(5);
            await context.DisposeAsync();
            if (savedViewId.HasValue || requestedView is not null)
            {
                savedView = SavedView.Load(settings, table, savedViewId, user.UserId, department, groups, userZone,
                    DateTimeOffset.UtcNow, RelativeDateMinimumTimeMilliseconds, QuickFilterOptions, requestedView);
                if (savedView is null)
                {
                    return NotFound;
                }
                fields = savedView.Fields;
                viewQuery = new(dbms, table, savedView.Query);
                viewQuery.ConfigureLinkTitles(savedView.Grid, DisplayLinkTitles);
            }
            if (viewQuery!.LinkTitles is { } titles)
            {
                await using var linkContext = connection.CreateCommand();
                linkContext.CommandText = query.ForLinkContext(table, titles);
                AddScope(linkContext, user, siteId);
                foreach (var parameter in titles.Parameters(context: true))
                {
                    AddParameter(linkContext, parameter.Name, parameter.Type, parameter.Value);
                }
                await using var targetSites = await linkContext.ExecuteReaderAsync(cancellationToken);
                while (await targetSites.ReadAsync(cancellationToken))
                {
                    titles.AddSite(targetSites.GetInt64(0), targetSites.GetString(1), targetSites.GetString(2),
                        Convert.ToInt64(targetSites.GetValue(3)), user.UserId, department, groups);
                }
                foreach (var parameter in titles.Parameters())
                {
                    AddParameter(command, parameter.Name, parameter.Type, parameter.Value);
                }
                if (savedView is not null && (savedView.LinkedFilters is not null || savedView.LinkedGroups is not null))
                {
                    var complete = savedView.Query with
                    {
                        Filters = savedView.Query.Filters.Concat(savedView.LinkedFilters?.Invoke(titles) ?? []).ToArray(),
                        FilterGroups = savedView.LinkedGroups?.Invoke(titles) ?? savedView.Query.FilterGroups
                    };
                    viewQuery = new(dbms, table, complete, titles);
                }
            }
            viewQuery.Authorize(settings, new(settings, user.UserId, department, groups, mask), savedView?.TrustedGrid, SearchDocuments);
            var storageZone = storedTimeZone ?? databaseTimeZone ?? RecordTimeConverter.ResolveDatabaseZone(databaseZone);
            command.CommandText = query.ForView(table, fields, viewQuery, includeTotalCount);
            AddParameter(command, "@viewSettings", DbType.String, settings);
            AddParameter(command, "@viewDept", DbType.Int32, department);
            AddParameter(command, "@viewGroups", DbType.String, groups);
            AddParameter(command, "@viewMask", DbType.Int64, mask);
            AddParameter(command, "@viewUserZone", DbType.String, userZone);
            foreach (var parameter in viewQuery.Parameters(storageZone))
            {
                AddParameter(command, parameter.Name, parameter.Type, parameter.Value);
            }
        }
        else
        {
            command.CommandText = recordId.HasValue ? query.ForRecord(table, fields) : query.For(table, fields, includeTotalCount);
        }

        var referencedFields = viewQuery is null ? fields : fields.Concat(viewQuery.ExtendedColumns).Concat(viewQuery.AttachmentColumns)
            .SelectMany(field => field.StorageColumns()).DistinctBy(field => field.Name).ToArray();
        if (referencedFields.Length > 0)
        {
            var types = await GetColumnTypesAsync(connection, table, cancellationToken);
            foreach (var field in referencedFields)
            {
                if (!types.TryGetValue(field.Name, out var dataType) || !field.MatchesType(dataType))
                {
                    throw new ArgumentException($"DB に対応する型の列が見つかりません: {field.Name}", nameof(columns));
                }
            }
        }
        if (viewQuery?.LinkTitles is { } linked)
        {
            foreach (var group in linked.StorageColumns().DistinctBy(field => (field.Table, field.Column.Name)).GroupBy(field => field.Table))
            {
                var types = await GetColumnTypesAsync(connection, group.Key, cancellationToken);
                foreach (var field in group)
                {
                    if (!types.TryGetValue(field.Column.Name, out var dataType) || !field.Column.MatchesType(dataType))
                    {
                        throw new ArgumentException($"リンク先に対応する型の列が見つかりません: {field.Column.Name}", nameof(columns));
                    }
                }
            }
        }

        AddScope(command, user, siteId);
        if (recordId is long id)
        {
            AddParameter(command, "@record", DbType.Int64, id);
        }
        else
        {
            AddParameter(command, "@after", DbType.Int64, afterId);
            AddParameter(command, "@offset", DbType.Int64, rowsToSkip);
            AddParameter(command, "@take", DbType.Int32, pageSize + 1);
        }

        var records = new List<PleasanterRecord>(pageSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        RecordTimeConverter? timeConverter = null;
        ExtendedColumn.SiteColumns? siteColumns = null;
        ColumnReadAccess? access = null;
        var gridRoles = RecordUser.All;
        var offsetPaging = offset.HasValue;
        var hasMore = false;
        long? totalCount = null;
        ReadResponseShape? shape = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            // LEFT JOIN はページに行がない場合もサイトの読取り可否を返す。
            if (reader.IsDBNull(0))
            {
                if (recordId.HasValue || Convert.ToInt32(reader.GetValue(reader.FieldCount - 1)) == 0)
                {
                    return NotFound;
                }
                if (viewQuery is not null && Convert.ToInt32(reader.GetValue(reader.FieldCount - 2)) == 0)
                {
                    throw new InvalidOperationException("取得中にサイトの設定または利用者の権限が変更されました。");
                }
                return new([], null) { TotalCount = ReadTotalCount() };
            }

            if (records.Count == pageSize)
            {
                hasMore = true;
                break;
            }

            if (access is null)
            {
                totalCount = ReadTotalCount();
                var settings = reader.GetString(6);
                access = new(settings, user.UserId, reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                    reader.GetString(8), Convert.ToInt64(reader.GetValue(9)));
                if (response is not null)
                {
                    shape = new(response, columns, settings);
                }
                if (savedView is not null)
                {
                    gridRoles = access.GridRecordUsers(savedView.Grid);
                }
                if (access.HasRule(idColumn))
                {
                    if (afterId != 0)
                    {
                        throw new ArgumentException("レコード ID に読取り制御があるサイトにはオフセットを指定してください。", nameof(afterId));
                    }

                    offsetPaging = true;
                }

                if (fields.Length > 0)
                {
                    siteColumns = ExtendedColumn.ReadSettings(settings);
                }
            }

            timeConverter ??= GetRecordTimeConverter(reader, timeZone);
            records.Add(ProjectRecord(reader, idColumn, fields, siteColumns, timeConverter, access,
                savedView?.Grid, gridRoles, viewQuery?.LinkTitles, shape));
        }

        if (shape is not null)
        {
            await reader.DisposeAsync();
            var userNames = await ReadResponseUserNamesAsync(connection, user.TenantId, shape.UserIds, cancellationToken);
            shape.Apply(records, userNames);
        }
        return new(records.AsReadOnly(), hasMore && !offsetPaging ? records[^1].Id : null)
        {
            NextOffset = hasMore && offsetPaging ? rowsToSkip + records.Count : null,
            TotalCount = totalCount
        };

        long? ReadTotalCount() => includeTotalCount ? Convert.ToInt64(reader.GetValue(reader.GetOrdinal("TotalCount"))) : null;
    }

    internal static PleasanterRecord ProjectRecord(
        DbDataReader reader, string idColumn, IReadOnlyList<ExtendedColumn> fields,
        ExtendedColumn.SiteColumns? siteColumns, RecordTimeConverter times, ColumnReadAccess access,
        IReadOnlySet<string>? grid = null, RecordUser gridRoles = RecordUser.All, LinkTitles? linkTitles = null,
        ReadResponseShape? shape = null,
        RecordUser? currentRecordUsers = null)
    {
        var recordUsers = (RecordUser)Convert.ToInt32(reader.GetValue(10)) & gridRoles;
        var record = new PleasanterRecord(
            Visible(idColumn) ? reader.GetInt64(0) : null,
            Visible("Title") && !reader.IsDBNull(1) ? reader.GetString(1) : null,
            Visible("CreatedTime") ? times.Convert(reader.GetDateTime(2)) : null,
            Visible("UpdatedTime") ? times.Convert(reader.GetDateTime(3)) : null);
        if (siteColumns is not null)
        {
            record = record with
            {
                Fields = ExtendedColumn.ReadFields(reader, fields, siteColumns, times, access, recordUsers,
                    firstOrdinal: 11, savedGrid: grid is not null, linkTitles: linkTitles, currentRecordUsers: currentRecordUsers)
            };
        }
        shape?.Capture(reader, record, idColumn, fields, Visible);
        return record;

        bool Visible(string column) => (grid is null || grid.Contains(column)) && access.Allows(column, recordUsers, currentRecordUsers);
    }

    private RecordTimeConverter GetRecordTimeConverter(DbDataReader reader, PleasanterTimeZone timeZone) => new(
        databaseTimeZone ?? RecordTimeConverter.ResolveDatabaseZone(reader.GetString(5)),
        storedTimeZone,
        timeZone == PleasanterTimeZone.User && !reader.IsDBNull(4) ? reader.GetString(4) : null);

    private async Task<Dictionary<string, string>> GetColumnTypesAsync(
        DbConnection connection, PleasanterTable table, CancellationToken cancellationToken, bool requireReadAccess = false,
        bool history = false)
    {
        var permissionFilter = requireReadAccess ? query.ColumnReadPermissionFilter : "";
        var cache = history ? historyColumnTypes : permissionFilter.Length == 0 ? columnTypes : readableColumnTypes;
        if (cache.TryGetValue(table, out var types))
        {
            return types;
        }

        await using var command = connection.CreateCommand();
        var scope = query.Schema is null ? "DATABASE()" : "@schema";
        command.CommandText = $"""
            SELECT COLUMN_NAME, DATA_TYPE
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = {scope} AND TABLE_NAME = @table{permissionFilter}
            """;
        if (query.Schema is not null)
        {
            AddParameter(command, "@schema", DbType.String, query.Schema);
        }

        AddParameter(command, "@table", DbType.String, history ? $"{table}_history" : table.ToString());
        types = new(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            types.Add(reader.GetString(0), reader.GetString(1));
        }

        return cache.GetOrAdd(table, types);
    }

    private static void AddParameter(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static void AddScope(DbCommand command, PleasanterUser user, long siteId)
    {
        AddParameter(command, "@tenant", DbType.Int32, user.TenantId);
        AddParameter(command, "@user", DbType.Int32, user.UserId);
        AddParameter(command, "@site", DbType.Int64, siteId);
    }
}
