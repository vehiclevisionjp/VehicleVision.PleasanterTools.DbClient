using System.Globalization;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed record LinkedField(string Name, string Source, long SiteId, ExtendedColumn Storage)
{
    public static LinkedField Parse(string name, IReadOnlyDictionary<string, SavedLink> links)
    {
        var comma = name.IndexOf(',');
        var tilde = name.IndexOf('~');
        if (tilde <= 0 || comma <= tilde + 1 || name.AsSpan(comma + 1).Contains(',')
            || !long.TryParse(name.AsSpan(tilde + 1, comma - tilde - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var site)
            || !links.TryGetValue(name[..tilde], out var link) || link.Multiple || !link.SiteIds.Contains(site))
        {
            throw new NotSupportedException($"保存済みビューのリンク先項目を特定できません: {name}");
        }
        var source = name[..tilde];
        if (ExtendedColumn.Parse(source).Kind != "Class")
        {
            throw new NotSupportedException("単一選択の分類項目からリンクした列を指定してください。");
        }
        var column = name[(comma + 1)..];
        var storage = ExtendedColumn.ParseGridColumn(column == "ResultId" ? PleasanterTable.Results : PleasanterTable.Issues, column);
        return new(name, source, site, storage);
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
