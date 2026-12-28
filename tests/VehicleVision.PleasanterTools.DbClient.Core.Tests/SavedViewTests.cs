namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class SavedViewTests
{
    [Theory]
    [InlineData(12, 0, "[]", true)]
    [InlineData(21, 7, "[]", true)]
    [InlineData(21, 0, "[5]", true)]
    [InlineData(21, 0, "[]", false)]
    public void 保存済みビューの利用者と組織とグループを照合する(int user, int dept, string groups, bool allowed)
    {
        const string settings = """
            {"GridColumns":["ResultId","Title"],"Views":[{"Id":2,"GridColumns":["NumA"],
                "Users":[12],"Depts":[7],"Groups":[5],"ColumnSorterHash":{"NumA":"desc"}}]}
            """;
        var saved = SavedView.Load(settings, PleasanterTable.Results, 2, user, dept, groups, "UTC");
        Assert.Equal(allowed, saved is not null);
        if (saved is not null)
        {
            Assert.Equal("NumA", Assert.Single(saved.Grid));
            Assert.True(Assert.Single(saved.Query.Sorts).Descending);
        }
    }

    [Fact]
    public void 保存済みビューに表示列がなければサイトの一覧項目を使う()
    {
        const string settings = """{"GridColumns":["ResultId","Title","Status"],"Views":[{"Id":2}]}""";
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 2, 12, 0, "[]", "UTC"));

        Assert.True(saved.Grid.SetEquals(["ResultId", "Title", "Status"]));
        Assert.Equal("Status", Assert.Single(saved.Fields).Name);
        Assert.Null(SavedView.Load(settings, PleasanterTable.Results, 3, 12, 0, "[]", "UTC"));
    }

    [Fact]
    public void 日付条件の固定日時を利用者のタイムゾーンとして扱う()
    {
        const string settings = """
            {"GridColumns":["IssueId"],"Views":[{"Id":3,
                "ColumnFilterHash":{"CompletionTime":"[\"2026/12/22 04:30:00,2026/12/22 10:00:00\"]"}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 3, 12, 0, "[]", "Asia/Tokyo"));
        var condition = Assert.Single(Assert.Single(saved.Query.Filters).AnyOf);

        Assert.Equal(PleasanterFilterOperator.Between, condition.Operator);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 4, 30, 0, TimeSpan.FromHours(9)), condition.Value);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.FromHours(9)), condition.UpperValue);
    }

    [Fact]
    public void 未対応のフィルタを外して取得することを防ぐ()
    {
        const string settings = """{"Views":[{"Id":2,"Search":"テスト"}]}""";

        Assert.Throws<NotSupportedException>(() => SavedView.Load(settings, PleasanterTable.Results, 2, 12, 0, "[]", "UTC"));
    }
}
