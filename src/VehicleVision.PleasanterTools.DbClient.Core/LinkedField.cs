using System.Globalization;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed record LinkHop(ExtendedColumn Column, long SiteId)
{
    public bool IsConfigured(IReadOnlyDictionary<string, SavedLink> links) =>
        links.TryGetValue(Column.Name, out var link) && !link.Multiple && link.SiteIds.Contains(SiteId);
}

internal sealed record LinkedField(string Name, IReadOnlyList<LinkHop> Path, ExtendedColumn Storage)
{
    public ExtendedColumn Source => Path[0].Column;
    public long SiteId => Path[^1].SiteId;

    public static LinkedField Parse(string name, IReadOnlyDictionary<string, SavedLink> links)
    {
        var comma = name.IndexOf(',');
        if (comma <= 0 || name.AsSpan(comma + 1).Contains(','))
        {
            throw new NotSupportedException($"保存済みビューのリンク先項目を特定できません: {name}");
        }
        var path = name[..comma].Split('-').Select(ParseHop).ToArray();
        if (!path[0].IsConfigured(links))
        {
            throw new NotSupportedException($"保存済みビューのリンク先項目を特定できません: {name}");
        }
        var column = name[(comma + 1)..];
        var storage = ExtendedColumn.ParseGridColumn(column == "ResultId" ? PleasanterTable.Results : PleasanterTable.Issues, column);
        return new(name, path, storage);
    }

    private static LinkHop ParseHop(string step)
    {
        var tilde = step.IndexOf('~');
        if (tilde <= 0 || !long.TryParse(step.AsSpan(tilde + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var site)
            || site <= 0)
        {
            throw new NotSupportedException($"リンク経路を解釈できません: {step}");
        }
        var column = ExtendedColumn.Parse(step[..tilde]);
        if (column.Kind != "Class")
        {
            throw new NotSupportedException("単一選択の分類項目からリンクした列を指定してください。");
        }
        return new(column, site);
    }

    public bool Supports(PleasanterTable table)
    {
        if (Storage.Name is "IssueId" or "ResultId" or "RemainingWorkValue"
            || ViewQuery.StandardKind(PleasanterTable.Issues, Storage.Name) is not null)
        {
            return Storage.Name == "RemainingWorkValue"
                ? table == PleasanterTable.Issues
                : ViewQuery.StandardKind(table, Storage.Name) is not null;
        }
        return true;
    }
}
