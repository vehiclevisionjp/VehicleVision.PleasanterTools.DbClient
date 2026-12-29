using System.Data;
using System.Data.Common;
using System.Globalization;

namespace VehicleVision.PleasanterTools.DbClient;

public enum PleasanterResponseFormat { Item, KeyValues }

public enum PleasanterKeyDisplay { LabelText, ColumnName }

public enum PleasanterValueDisplay { DisplayValue, Value, Text }

/// <summary>KeyValues の列別表示設定。null の設定は応答全体の指定を引き継ぐ。</summary>
public sealed record PleasanterColumnDisplay(PleasanterKeyDisplay? Key = null, PleasanterValueDisplay? Value = null);

/// <summary>権限を適用した列を ApiData に格納する形式。</summary>
public sealed record PleasanterResponseOptions
{
    public PleasanterResponseFormat Format { get; init; }
    public PleasanterKeyDisplay KeyDisplay { get; init; }
    public PleasanterValueDisplay ValueDisplay { get; init; }
    public IReadOnlyDictionary<string, PleasanterColumnDisplay>? ColumnOverrides { get; init; }
    public CultureInfo Culture { get; init; } = CultureInfo.InvariantCulture;
}

public sealed partial class PleasanterDbClient
{
    /// <summary>通常の一覧、列条件つき一覧、または保存済みビューを取得し、ApiData に表示用の列を返す。</summary>
    public Task<PleasanterPage> ReadFormattedPageAsync(
        PleasanterUser user,
        long siteId,
        PleasanterResponseOptions response,
        IReadOnlyCollection<string>? columns = null,
        PleasanterView? view = null,
        int? savedViewId = null,
        long offset = 0,
        int pageSize = 100,
        bool includeTotalCount = false,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default)
    {
        ValidateResponse(response);
        if (savedViewId is int id)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id, nameof(savedViewId));
            if (view is not null)
            {
                throw new ArgumentException("表示する列条件または保存済みビューのいずれかを指定してください。", nameof(view));
            }
        }

        return ReadAsync(user, siteId, columns ?? [], null, 0, offset, pageSize, timeZone, cancellationToken,
            view, savedViewId, includeTotalCount, response);
    }

    /// <summary>閲覧可能なレコードを取得し、ApiData に表示用の列を返す。</summary>
    public async Task<PleasanterRecord?> ReadFormattedRecordAsync(
        PleasanterUser user,
        long siteId,
        long recordId,
        PleasanterResponseOptions response,
        IReadOnlyCollection<string>? columns = null,
        PleasanterTimeZone timeZone = PleasanterTimeZone.User,
        CancellationToken cancellationToken = default)
    {
        ValidateResponse(response);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordId);
        var result = await ReadAsync(user, siteId, columns ?? [], recordId, 0, null, 1, timeZone, cancellationToken,
            response: response);
        return result.Records.Count == 0 ? null : result.Records[0];
    }

    private static void ValidateResponse(PleasanterResponseOptions response)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(response.Culture, nameof(response));
        if (!Enum.IsDefined(response.Format) || !Enum.IsDefined(response.KeyDisplay) || !Enum.IsDefined(response.ValueDisplay)
            || response.ColumnOverrides?.Values.Any(column => column is null
                || column.Key is { } key && !Enum.IsDefined(key)
                || column.Value is { } value && !Enum.IsDefined(value)) == true)
        {
            throw new ArgumentException("応答の表示形式に未定義の値が含まれています。", nameof(response));
        }
    }

    private async Task<Dictionary<int, string>> ReadResponseUserNamesAsync(
        DbConnection connection, int tenantId, IEnumerable<int> userIds, CancellationToken cancellationToken)
    {
        var names = new Dictionary<int, string>();
        foreach (var ids in userIds.Chunk(500))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = query.ForResponseUserNames(ids.Length);
            AddParameter(command, "@tenant", DbType.Int32, tenantId);
            for (var index = 0; index < ids.Length; index++)
            {
                AddParameter(command, $"@displayUser{index}", DbType.Int32, ids[index]);
            }
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(1))
                {
                    names.Add(reader.GetInt32(0), reader.GetString(1));
                }
            }
        }
        return names;
    }
}

internal sealed partial class ReadQuery
{
    public string ForResponseUserNames(int count)
    {
        var schema = Schema is null ? "" : $"\"{Schema}\".";
        var parameters = string.Join(", ", Enumerable.Range(0, count).Select(index => $"@displayUser{index}"));
        return Quote($"""
            SELECT "UserId", "Name" FROM {schema}"Users"
            WHERE "TenantId" = @tenant AND "UserId" IN ({parameters});
            """);
    }
}
