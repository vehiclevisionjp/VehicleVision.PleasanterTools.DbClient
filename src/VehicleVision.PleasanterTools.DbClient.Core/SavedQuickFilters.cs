using System.Data;

namespace VehicleVision.PleasanterTools.DbClient;

internal sealed record SavedQuickFilters(
    int UserId,
    int CompletionCode,
    bool? NegateIncomplete,
    bool? NegateOwn,
    bool? NegateDelay,
    bool? NegateOverdue,
    (DateTime Start, DateTime End, bool Negated)? NearCompletion)
{
    public void Authorize(ColumnReadAccess access)
    {
        Require("Status", NeedsCompletionCode);
        Require("Manager", NegateOwn.HasValue);
        Require("Owner", NegateOwn.HasValue);
        Require("CompletionTime", NearCompletion.HasValue || NegateDelay.HasValue || NegateOverdue.HasValue);
        Require("ProgressRate", NegateDelay.HasValue);
        Require("StartTime", NegateDelay.HasValue);
        Require("CreatedTime", NegateDelay.HasValue);

        void Require(string name, bool used)
        {
            if (used && !access.Allows(name, RecordUser.None))
            {
                throw new ArgumentException("簡易フィルタに必要な項目を閲覧できません。", "view");
            }
        }
    }

    public string Sql(PleasanterDbms dbms)
    {
        const string incomplete = """r."Status" < @quickCompletionCode""";
        const string complete = """r."Status" >= @quickCompletionCode""";
        const string completion = "r.\"CompletionTime\"";
        var clauses = new List<string>(5);
        if (NegateIncomplete is bool notIncomplete)
        {
            clauses.Add(notIncomplete ? complete : incomplete);
        }
        if (NegateOwn is bool notOwn)
        {
            clauses.Add(notOwn ? """(r."Manager" <> @quickUser AND r."Owner" <> @quickUser)"""
                : """(r."Manager" = @quickUser OR r."Owner" = @quickUser)""");
        }
        if (NearCompletion is { } range)
        {
            clauses.Add($"{completion} {(range.Negated ? "NOT BETWEEN" : "BETWEEN")} @quickNearStart AND @quickNearEnd");
        }

        var now = dbms switch
        {
            PleasanterDbms.SqlServer => "GETDATE()",
            PleasanterDbms.MySql => "CURRENT_TIMESTAMP(3)",
            _ => "CURRENT_TIMESTAMP"
        };
        if (NegateDelay is bool notDelayed)
        {
            const string start = """COALESCE(r."StartTime", r."CreatedTime")""";
            var elapsed = Difference(now, start);
            var duration = Difference(completion, start);
            var scheduled = $"(CASE WHEN {completion} < {now} THEN 100 "
                + $"ELSE COALESCE(100 * ({elapsed} / NULLIF({duration}, 0)), 0) END)";
            clauses.Add(notDelayed ? $"""({complete} OR r."ProgressRate" >= {scheduled})"""
                : $"""({incomplete} AND r."ProgressRate" < {scheduled})""");
        }
        if (NegateOverdue is bool notOverdue)
        {
            clauses.Add(notOverdue ? $"({complete} OR {completion} >= {now})"
                : $"({incomplete} AND {completion} < {now})");
        }
        return string.Concat(clauses.Select(clause => " AND " + clause));

        string Difference(string end, string beginning) => dbms switch
        {
            PleasanterDbms.SqlServer => $"CAST(DATEDIFF(second, {beginning}, {end}) AS float)",
            // MySQL の数値化された TIME は秒数ではなく HHMMSS 形式で比較される。
            PleasanterDbms.MySql => $"CAST(TIMEDIFF({beginning}, {end}) AS float)",
            _ => $"(EXTRACT(EPOCH FROM {end}) - EXTRACT(EPOCH FROM {beginning}))"
        };
    }

    public IEnumerable<(string Name, DbType Type, object Value)> Parameters()
    {
        if (NeedsCompletionCode)
        {
            yield return ("@quickCompletionCode", DbType.Int32, CompletionCode);
        }
        if (NegateOwn.HasValue)
        {
            yield return ("@quickUser", DbType.Int32, UserId);
        }
        if (NearCompletion is { } range)
        {
            yield return ("@quickNearStart", DbType.DateTime2, range.Start);
            yield return ("@quickNearEnd", DbType.DateTime2, range.End);
        }
    }

    private bool NeedsCompletionCode => NegateIncomplete.HasValue || NegateDelay.HasValue || NegateOverdue.HasValue;
}
