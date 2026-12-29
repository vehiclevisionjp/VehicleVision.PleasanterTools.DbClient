using System.Text.Json;
using System.Text.Json.Serialization;

namespace VehicleVision.PleasanterTools.DbClient;

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<SitePermission>))]
internal enum SitePermission : long
{
    NotSet = 0,
    Read = 1,
    Create = 2,
    Update = 4,
    Delete = 8,
    SendMail = 16,
    Export = 32,
    Import = 64,
    ManageSite = 128,
    ManagePermission = 256,
    ManageTenant = 1L << 30,
    ManageService = 1L << 31
}

[Flags]
internal enum RecordUser
{
    None = 0,
    Manager = 1,
    Owner = 2,
    Creator = 4,
    Updator = 8,
    All = Manager | Owner | Creator | Updator
}

internal sealed class ColumnReadAccess
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly Dictionary<string, Rule?> rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly int userId;
    private readonly int deptId;
    private readonly HashSet<int> groups;
    private readonly SitePermission sitePermissions;

    public ColumnReadAccess(string settings, int userId, int deptId, string groupsJson, long sitePermissions)
    {
        this.userId = userId;
        this.deptId = deptId;
        groups = JsonSerializer.Deserialize<HashSet<int>>(groupsJson) ?? [];
        this.sitePermissions = (SitePermission)sitePermissions;

        using var document = JsonDocument.Parse(settings);
        var properties = document.RootElement.EnumerateObject()
            .Where(property => property.Name.Equals("ReadColumnAccessControls", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (properties.Length == 0 || properties is [{ Value.ValueKind: JsonValueKind.Null }])
        {
            return;
        }

        if (properties.Length != 1 || properties[0].Value.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("読取り項目制御の設定を特定できません。");
        }

        foreach (var item in properties[0].Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                item.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                    .Any(group => group.Skip(1).Any()))
            {
                throw new JsonException("読取り項目制御の項目が重複しているか、形式が未対応です。");
            }

            var rule = item.Deserialize<Rule>(JsonOptions);
            if (rule is null || string.IsNullOrWhiteSpace(rule.ColumnName))
            {
                throw new JsonException("読取り項目制御の列名を特定できません。");
            }

            if (!rules.TryAdd(rule.ColumnName, rule))
            {
                rules[rule.ColumnName] = null;
            }
        }
    }

    public bool HasRule(string column) => rules.ContainsKey(column);

    public RecordUser GridRecordUsers(IReadOnlySet<string> grid)
    {
        // 標準 API の一覧では作成者と更新者が常に取得候補となる。
        var roles = RecordUser.None;
        if (grid.Contains("Manager") && Allows("Manager", RecordUser.All))
        {
            roles |= RecordUser.Manager;
        }
        if (grid.Contains("Owner") && Allows("Owner", RecordUser.All))
        {
            roles |= RecordUser.Owner;
        }
        if (Allows("Creator", RecordUser.All))
        {
            roles |= RecordUser.Creator;
        }
        if (Allows("Updator", RecordUser.All))
        {
            roles |= RecordUser.Updator;
        }
        return roles;
    }

    public bool Allows(string column, RecordUser recordUsers, RecordUser? currentRecordUsers = null)
    {
        if (!rules.TryGetValue(column, out var rule))
        {
            return true;
        }

        if (rule is null || rule.Unknown is { Count: > 0 } || rule.AllowedUsers is { Length: > 0 })
        {
            return false;
        }

        var required = rule.Type.GetValueOrDefault();
        if (rule.Users is not { Length: > 0 } && rule.Depts is not { Length: > 0 }
            && rule.Groups is not { Length: > 0 } && rule.RecordUsers is not { Length: > 0 }
            && required == SitePermission.NotSet)
        {
            return true;
        }

        return (rule.Users?.Contains(userId) == true || rule.Users?.Contains(-1) == true)
            || (deptId > 0 && rule.Depts?.Contains(deptId) == true)
            || (rule.Groups?.Any(groups.Contains) == true)
            || (required != SitePermission.NotSet && (sitePermissions & required) == required)
            || (MatchesRecordRole(recordUsers)
                && (currentRecordUsers is not { } current || MatchesRecordRole(current)));

        bool MatchesRecordRole(RecordUser users) =>
            rule.RecordUsers?.Any(role => (users & RoleOf(role)) != RecordUser.None) == true;
    }

    private static RecordUser RoleOf(string role) => role switch
    {
        "Manager" => RecordUser.Manager,
        "Owner" => RecordUser.Owner,
        "Creator" => RecordUser.Creator,
        "Updator" => RecordUser.Updator,
        _ => RecordUser.None
    };

    private sealed class Rule
    {
        public string? ColumnName { get; init; }
        public int[]? Users { get; init; }
        public int[]? Depts { get; init; }
        public int[]? Groups { get; init; }
        public SitePermission? Type { get; init; }
        public string[]? RecordUsers { get; init; }
        public string[]? AllowedUsers { get; init; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Unknown { get; init; }
    }
}
