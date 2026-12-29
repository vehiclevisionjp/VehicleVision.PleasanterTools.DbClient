using System.Text.Json;

namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class RequestedViewTests
{
    [Theory]
    [InlineData("MergeSessionViewFilters")]
    [InlineData("MergeSessionViewSorters")]
    [InlineData("ApiDataType")]
    [InlineData("ApiColumnHash")]
    [InlineData("ColumnFilterExpressions")]
    [InlineData("OnSelectingWhere")]
    public void 未対応の設定は値にかかわらず拒否する(string property)
    {
        var request = JsonSerializer.Serialize(new Dictionary<string, object> { [property] = false });
        Assert.Throws<NotSupportedException>(() => RequestedView.Parse(request));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"Search":10}""")]
    [InlineData("""{"GridColumns":["Status","Status"]}""")]
    [InlineData("""{"Search":"","search":""}""")]
    [InlineData("""{"Own":"false"}""")]
    [InlineData("""{"ColumnSorterHash":{"Status":"release"}}""")]
    [InlineData("""{"ColumnFilterSearchTypes":{"ClassA":"unrecognized"}}""")]
    public void 誤った型や重複する項目は拒否する(string request)
    {
        Assert.Throws<JsonException>(() => RequestedView.Parse(request));
    }

    [Theory]
    [InlineData("""{"ColumnFilterHash":{"Status":null}}""")]
    [InlineData("""{"ColumnFilterHash":{"Status":100,"Status":200}}""")]
    [InlineData("""{"ColumnFilterHash":{"or_Test":"[]"}}""")]
    [InlineData("""{"ColumnFilterHash":{"or_Test":{}}}""")]
    [InlineData("""{"ColumnFilterNegatives":["ClassA"]}""")]
    [InlineData("""{"ColumnFilterSearchTypes":{"ClassA":"ExactMatch"}}""")]
    public void 未定義の条件や不正な条件グループを外して検索しない(string request)
    {
        Assert.Throws<JsonException>(() => Load("""{"UseNegativeFilters":true}""", request));
    }

    [Fact]
    public void サイトで否定が無効なら否定の指定を拒否する()
    {
        Assert.Throws<NotSupportedException>(() => Load("{}", """
            {"ColumnFilterHash":{"Status":100},"ColumnFilterNegatives":["Status"]}
            """));
    }

    [Fact]
    public void 保存済みビューとリクエストの優先規則を適用する()
    {
        const string settings = """
            {"GridColumns":["ResultId","Status","ClassA","ClassB","CheckA"],"SearchType":30,"UseNegativeFilters":true,
             "Views":[{"Id":1,"GridColumns":["ResultId","ClassA"],"Own":true,"Search":"stored",
              "ColumnFilterHash":{"Status":100,"ClassA":"saved","ClassB":"retain","or_group":{"ClassA":"discard"}},
              "ColumnFilterSearchTypes":{"ClassA":"ForwardMatch","ClassB":"ExactMatch"},
              "ColumnFilterNegatives":["ClassA","ClassB"],
              "ColumnSorterHash":{"Status":"desc","ClassA":"asc"}}]}
            """;
        const string request = """
            {"GridColumns":["ResultId","Status","CheckA","ClassB"],"Own":false,"Incomplete":true,"Search":"current",
             "ColumnFilterHash":{"Status":200,"ClassA":"incoming","CheckA":false,"or_group":"{\"Status\":300,\"ClassA\":\"value\"}"},
             "ColumnFilterSearchTypes":{"ClassA":"ExactMatch"},
             "ColumnFilterNegatives":["or_group\\Status"],
             "ColumnSorterHash":{"CheckA":"desc","Status":"asc"}}
            """;
        var view = Load(settings, request, 1);
        Assert.True(view.Grid.SetEquals(["ResultId", "Status", "CheckA", "ClassB"]));
        Assert.True(view.TrustedGrid!.SetEquals(["ResultId", "ClassA"]));
        Assert.Equal([new PleasanterSort("CheckA", true), new("Status"), new("ClassA")], view.Query.Sorts);
        Assert.Equal("current", view.Query.Search!.Text);
        Assert.False(view.Query.QuickFilters!.NegateOwn);
        Assert.False(view.Query.QuickFilters.NegateIncomplete);
        var filters = view.Query.Filters.ToDictionary(filter => filter.Column);
        Assert.Equal(200, Assert.Single(filters["Status"].AnyOf).Value);
        Assert.False(filters["ClassA"].Negated);
        Assert.Equal(PleasanterFilterOperator.Equal, Assert.Single(filters["ClassA"].AnyOf).Operator);
        Assert.True(filters["ClassB"].Negated);
        Assert.Equal(PleasanterFilterOperator.Equal, Assert.Single(filters["ClassB"].AnyOf).Operator);
        Assert.Equal(false, Assert.Single(filters["CheckA"].AnyOf).Value);
        var group = Assert.Single(view.Query.FilterGroups);
        Assert.True(group.MatchAny);
        Assert.True(group.Filters[0].Negated);
        Assert.Equal(300, Assert.Single(group.Filters[0].AnyOf).Value);
    }

    [Fact]
    public void 未許可の保存済みビューをリクエストで上書きできない()
    {
        var request = RequestedView.Parse("""{"GridColumns":["ResultId"],"Search":"current"}""");
        Assert.Null(SavedView.Load("""{"Views":[{"Id":1,"Users":[201]}]}""",
            PleasanterTable.Results, 1, 202, 0, "[]", "UTC", request: request));
    }

    [Fact]
    public void 入力の一覧列でサイトの無効な追加項目を有効化できない()
    {
        const string request = """{"GridColumns":["ResultId","ClassA"]}""";
        Assert.Throws<ArgumentException>(() => Load("""{"GridColumns":["ResultId"]}""", request));
        var view = Load("""{"GridColumns":["ResultId"],"EditorColumns":["ClassA"]}""", request);
        Assert.True(view.Grid.SetEquals(["ResultId", "ClassA"]));
    }

    [Fact]
    public void リクエストの条件にも列の閲覧権限を適用する()
    {
        const string settings = """
            {"GridColumns":["ResultId","ClassA"],"ReadColumnAccessControls":[{"ColumnName":"ClassA","Users":[201]}]}
            """;
        var view = Load(settings, """{"ColumnFilterHash":{"or_test":{"ClassA":"value","Status":200}}}""");
        var query = new ViewQuery(PleasanterDbms.MySql, PleasanterTable.Results, view.Query);
        Assert.Throws<ArgumentException>(() => query.Authorize(settings, new(settings, 202, 0, "[]", 1), view.TrustedGrid));
    }

    private static SavedView Load(string settings, string request, int? viewId = null) =>
        Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, viewId, 202, 0, "[]", "UTC",
            new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero), request: RequestedView.Parse(request)));
}
