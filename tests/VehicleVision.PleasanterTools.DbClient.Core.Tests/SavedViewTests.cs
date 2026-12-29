namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class SavedViewTests
{
    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, "ILIKE")]
    [InlineData(PleasanterDbms.SqlServer, "LIKE")]
    [InlineData(PleasanterDbms.MySql, "LIKE")]
    public void 保存済みの列間条件に否定と空欄と複数選択を組み合わせる(PleasanterDbms dbms, string op)
    {
        const string settings = """
            {"GridColumns":["ResultId","ClassA","ClassB"],"UseNegativeFilters":true,
             "Columns":[{"ColumnName":"ClassB","MultipleSelections":true,"ChoicesText":"a\nb"}],
             "Views":[{"Id":1,"ColumnFilterHash":{"or_1":{"ClassA":" ","ClassB":["a","\t"]}},
                       "ColumnFilterNegatives":["or_1\\ClassB"]}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid);

        Assert.Contains("""COALESCE(r."ClassA", '') = ''""", view.FilterSql);
        Assert.Contains("""OR (CASE WHEN""", view.FilterSql);
        Assert.Contains($"""r."ClassB" {op} @viewFilter1""", view.FilterSql);
        Assert.Contains("""COALESCE(r."ClassB", '') IN ('', '[]')""", view.FilterSql);
        Assert.Equal("%\"a\"%", Assert.Single(view.Parameters(TimeZoneInfo.Utc)).Value);
    }

    [Fact]
    public void 列間条件でも読取り権限がない項目の否定と空欄を拒否する()
    {
        const string settings = """
            {"EditorColumns":["ClassA","ClassB"],"ReadColumnAccessControls":[{"ColumnName":"ClassB","Users":[201]}]}
            """;
        var view = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Results, new()
        {
            FilterGroups = [new(true, [new("ClassA", [new(PleasanterFilterOperator.Equal,"red")]),
                new("ClassB", [PleasanterFilterValue.Blank]) { Negated = true }])]
        });

        Assert.Throws<ArgumentException>(() => view.Authorize(settings, new(settings, 202, 0, "[]", 1)));
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, "json_array_elements_text", "json_agg", "LIMIT 1")]
    [InlineData(PleasanterDbms.SqlServer, "OPENJSON", "FOR JSON PATH", "TOP (1)")]
    [InlineData(PleasanterDbms.MySql, "JSON_TABLE", "JSON_ARRAYAGG", "LIMIT 1")]
    public void 複数選択の各段を展開して閲覧可能な値だけで表示と条件と並び順を計算する(
        PleasanterDbms dbms, string expansion, string aggregate, string first)
    {
        const string name = "ClassA~9003-ClassB~9004,NumA";
        const string settings = """
            {"GridColumns":["ResultId","ClassA~9003-ClassB~9004,NumA"],"EditorColumns":["ClassA"],
             "Links":[{"ColumnName":"ClassA","SiteId":9003}],
             "Columns":[{"ColumnName":"ClassA","MultipleSelections":true}],
             "Views":[{"Id":1,"ColumnFilterHash":{"ClassA~9003-ClassB~9004,NumA":"[\"20\"]"},
                              "ColumnSorterHash":{"ClassA~9003-ClassB~9004,NumA":"desc"}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var initial = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        initial.ConfigureLinkTitles(saved.Grid, display: false);
        var titles = Assert.IsType<LinkTitles>(initial.LinkTitles);
        titles.AddSite(9003, "Issues", """
            {"Links":[{"ColumnName":"ClassB","SiteId":9004}],"Columns":[{"ColumnName":"ClassB","MultipleSelections":true}],
             "ReadColumnAccessControls":[{"ColumnName":"ClassB","RecordUsers":["Owner"]}]}
            """, 0, 202, 0, "[]");
        titles.AddSite(9004, "Results", """{"ReadColumnAccessControls":[{"ColumnName":"NumA","RecordUsers":["Manager"]}]}""",
            0, 202, 0, "[]");
        var view = new ViewQuery(dbms, PleasanterTable.Results, saved.Query with { Filters = saved.LinkedFilters!(titles).ToArray() }, titles);
        view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid);
        var sql = new ReadQuery(dbms, "Custom.Schema", true).ForView(PleasanterTable.Results, saved.Fields, view).Replace('`', '"');

        Assert.True(titles.ProjectsMultiple(name));
        Assert.Empty(titles.Joins(""));
        Assert.Contains(expansion, sql);
        Assert.Contains(aggregate, sql);
        Assert.Contains(first, view.SortProjection);
        Assert.Contains("(SELECT 1 FROM (SELECT 1 AS root)", view.FilterSql);
        Assert.Contains(dbms == PleasanterDbms.MySql ? "LIMIT 1) IS NOT NULL" : "EXISTS (SELECT 1", view.FilterSql);
        Assert.Contains("""linked0."Owner" = @user""", sql);
        Assert.Contains("""linked1."Manager" = @user""", sql);
        Assert.Contains("""JOIN "Custom.Schema"."Issues" linked0""", sql);
        Assert.DoesNotContain("/*LINK_SCHEMA*/", sql);
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, "ILIKE")]
    [InlineData(PleasanterDbms.SqlServer, "LIKE")]
    [InlineData(PleasanterDbms.MySql, "LIKE")]
    public void リンクの保存値で絞り込み空欄も選択できる(PleasanterDbms dbms, string like)
    {
        const string settings = """
            {"GridColumns":["ResultId","ClassA","ClassB"],
             "Links":[{"ColumnName":"ClassA","SiteId":9003}],
             "Columns":[{"ColumnName":"ClassB","MultipleSelections":true,"ChoicesText":"[{\"SiteId\":9003}]"}],
             "Views":[{"Id":1,"ColumnFilterHash":{"ClassA":["42","\t"],"ClassB":["42","\t"]}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid);

        Assert.Equal(new[] { "ClassA", "ClassB" }, saved.Fields.Select(column => column.Name));
        Assert.Contains("""r."ClassA" = @viewFilter0""", view.FilterSql);
        Assert.Contains($"""r."ClassB" {like} @viewFilter2""", view.FilterSql);
        Assert.Contains("""COALESCE(r."ClassB", '') IN ('', '[]')""", view.FilterSql);
        Assert.Collection(view.Parameters(TimeZoneInfo.Utc),
            parameter => Assert.Equal("42", parameter.Value),
            parameter => Assert.Equal("%\"42\"%", parameter.Value));
    }

    [Fact]
    public void 複数リンクの完全一致はIDの順序を含む保存値を使う()
    {
        const string settings = """
            {"GridColumns":["ResultId"],"EditorColumns":["ClassA"],
             "Columns":[{"ColumnName":"ClassA","MultipleSelections":true,"ChoicesText":"[[9003]]"}],
             "Views":[{"Id":1,"ColumnFilterHash":{"ClassA":["42","13"]},"ColumnFilterSearchTypes":{"ClassA":2}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Results, saved.Query);
        view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid);

        Assert.Contains("""r."ClassA" = @viewFilter0""", view.FilterSql);
        Assert.Equal("""["42","13"]""", Assert.Single(view.Parameters(TimeZoneInfo.Utc)).Value);
    }

    [Fact]
    public void リンクのタイトル順を保存されたID順に置き換えない()
    {
        const string settings = """
            {"GridColumns":["ResultId","ClassA"],"Links":[{"ColumnName":"ClassA","SiteId":9003}],
             "Views":[{"Id":1,"ColumnSorterHash":{"ClassA":"asc"}}]}
            """;

        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Results, saved.Query);
        view.ConfigureLinkTitles(saved.Grid, display: false);
        Assert.Contains("""SELECT lt."Title" FROM link_items lt""", view.SortProjection);
        Assert.DoesNotContain("""COALESCE(r."ClassA", '')""", view.SortProjection);
        Assert.Null(view.LinkTitles!.Display("ClassA"));
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql)]
    [InlineData(PleasanterDbms.SqlServer)]
    [InlineData(PleasanterDbms.MySql)]
    public void リンク先の読取り権限とタイトル構成列を表示にもソートにも適用する(PleasanterDbms dbms)
    {
        const string settings = """
            {"GridColumns":["ResultId","ClassA","ClassB"],"Links":[{"ColumnName":"ClassA","SiteId":9003}],
             "Columns":[{"ColumnName":"ClassB","MultipleSelections":true,"ChoicesText":"[[9004]]"}],
             "Views":[{"Id":1,"ColumnSorterHash":{"ClassA":"asc"}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        view.ConfigureLinkTitles(saved.Grid, display: true);
        var titles = Assert.IsType<LinkTitles>(view.LinkTitles);
        titles.AddSite(9003, "Results", """{"TitleColumns":["ClassH"],"ReadColumnAccessControls":[{"ColumnName":"ClassH","Users":[201]}]}""",
            1, 202, 0, "[]");
        titles.AddSite(9004, "Issues", """{"ReadColumnAccessControls":[{"ColumnName":"Title","RecordUsers":["Manager"]}]}""",
            0, 202, 0, "[]");

        var sql = new ReadQuery(dbms, "Custom.Schema", readDatabaseTimeZone: true)
            .ForView(PleasanterTable.Results, saved.Fields, view);
        sql = sql.Replace('`', '"');
        Assert.Contains("""(ls."SiteId" = @linkSite1 AND ls."ReferenceType" = 'Issues'""", sql);
        Assert.DoesNotContain("""li."SiteId" = @linkSite0""", sql);
        Assert.Contains("""lr."Manager" = @user""", sql);
        Assert.Contains("""a."ReferenceId" = li."ReferenceId" AND (a."PermissionType" & 1) = 1""", sql);
        Assert.Contains("""lt."Title" FROM link_items lt""", sql);
        Assert.Contains("""ls."PermissionMask" = @linkMask1""", sql);
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql)]
    [InlineData(PleasanterDbms.SqlServer)]
    [InlineData(PleasanterDbms.MySql)]
    public void リンク先の列権限を表示とフィルタとソートに適用する(PleasanterDbms dbms)
    {
        const string settings = """
            {"GridColumns":["ResultId","ClassA~9003,NumA","ClassA~9003,DescriptionA"],"EditorColumns":["ClassA"],
             "Links":[{"ColumnName":"ClassA","SiteId":9003}],
             "Views":[{"Id":1,"ColumnFilterHash":{"ClassA~9003,DescriptionA":"word","ClassA~9003,NumA":"[\"5,10\"]"},
                       "ColumnSorterHash":{"ClassA~9003,DescriptionA":"asc","ClassA~9003,NumA":"desc"}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var initial = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        initial.ConfigureLinkTitles(saved.Grid, display: false);
        var titles = Assert.IsType<LinkTitles>(initial.LinkTitles);
        titles.AddSite(9003, "Results",
            """{"ReadColumnAccessControls":[{"ColumnName":"DescriptionA","Users":[201]},{"ColumnName":"NumA","RecordUsers":["Owner"]}]}""",
            0, 202, 0, "[]");
        var complete = saved.Query with { Filters = saved.LinkedFilters!(titles).ToArray() };
        var view = new ViewQuery(dbms, PleasanterTable.Results, complete, titles);
        view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid);
        var sql = new ReadQuery(dbms, "Custom.Schema", true).ForView(PleasanterTable.Results, saved.Fields, view).Replace('`', '"');

        Assert.Contains("""LEFT JOIN "Custom.Schema"."Results" linked0""", sql);
        Assert.Contains("""linked0."Owner" = @user""", sql);
        Assert.Contains("""NULL AS "LinkedField1" """.TrimEnd(), sql);
        Assert.DoesNotContain("""linked0."DescriptionA" """.TrimEnd(), sql);
        Assert.Contains("AND (1 = 0)", sql);
        Assert.Contains("""linked0."NumA" BETWEEN @viewFilter1 AND @viewUpper1""", sql);
        Assert.Contains("""COALESCE(NULL, '') AS "ViewSort0" """.TrimEnd(), sql);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void 多段リンクでは各段の設定とリンク元項目の権限を確認する(bool configured, bool canFollow)
    {
        const string settings = """
            {"GridColumns":["ResultId","ClassA~9003-ClassB~9004,NumA","ClassA~9003-ClassB~9004-ClassC~9005,NumA"],
             "EditorColumns":["ClassA"],"Links":[{"ColumnName":"ClassA","SiteId":9003}],"Views":[{"Id":1}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Results, saved.Query);
        view.ConfigureLinkTitles(saved.Grid, display: false);
        var titles = Assert.IsType<LinkTitles>(view.LinkTitles);
        var links = configured ? """[{"ColumnName":"ClassB","SiteId":9004}]""" : "[]";
        var middle = canFollow
            ? $$"""{"Links":{{links}},"ReadColumnAccessControls":[{"ColumnName":"ClassB","RecordUsers":["Owner"]}]}"""
            : $$"""{"Links":{{links}},"ReadColumnAccessControls":[{"ColumnName":"ClassB","Users":[201]}]}""";
        titles.AddSite(9003, "Issues", middle, 0, 202, 0, "[]");
        titles.AddSite(9004, "Results", """{"Links":[{"ColumnName":"ClassC","SiteId":9005}]}""", 1, 202, 0, "[]");
        titles.AddSite(9005, "Issues", "{}", 1, 202, 0, "[]");
        view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid);
        var joins = titles.Joins("");

        if (configured && canFollow)
        {
            Assert.Equal(3, joins.Split("LEFT JOIN", StringSplitOptions.None).Length - 1);
            Assert.Contains("""linked0."Owner" = @user""", joins);
            Assert.Contains("""le."SourceId" = @linkSite0""", joins);
            Assert.Contains("""linked1."ClassC" """.TrimEnd(), joins);
            Assert.Contains(titles.StorageColumns(), field => field.Table == PleasanterTable.Issues && field.Column.Name == "ClassB");
        }
        else
        {
            Assert.Empty(joins);
            Assert.All(saved.Fields, field => Assert.Equal("NULL", titles.ProjectedValue(field.Name)));
        }
    }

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

    [Theory]
    [InlineData("Ymdhms", 22)]
    [InlineData("Ymd", 23)]
    public void 日付条件の固定日時を利用者のタイムゾーンとして扱う(string editorFormat, int day)
    {
        var settings = $$"""
            {"GridColumns":["IssueId"],"Columns":[{"ColumnName":"CompletionTime","EditorFormat":"{{editorFormat}}"}],"Views":[{"Id":3,
                "ColumnFilterHash":{"CompletionTime":"[\"2026/12/22 04:30:00,2026/12/22 10:00:00\"]"} }]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 3, 12, 0, "[]", "Asia/Tokyo"));
        var condition = Assert.Single(Assert.Single(saved.Query.Filters).AnyOf);

        Assert.Equal(PleasanterFilterOperator.Between, condition.Operator);
        Assert.Equal(new DateTimeOffset(2026, 12, day, 4, 30, 0, TimeSpan.FromHours(9)), condition.Value);
        Assert.Equal(new DateTimeOffset(2026, 12, day, 10, 0, 0, TimeSpan.FromHours(9)), condition.UpperValue);
    }

    [Fact]
    public void 未対応のフィルタを外して取得することを防ぐ()
    {
        const string settings = """{"Views":[{"Id":2,"KeepFilterState":true}]}""";

        Assert.Throws<NotSupportedException>(() => SavedView.Load(settings, PleasanterTable.Results, 2, 12, 0, "[]", "UTC"));
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, """view_item."FullText" %> @savedSearch0""", 2)]
    [InlineData(PleasanterDbms.SqlServer, """CONTAINS(view_item."FullText", @savedSearch0)""", 3)]
    [InlineData(PleasanterDbms.MySql, """MATCH(view_item.`FullText`) AGAINST (@savedSearch0 IN BOOLEAN MODE)""", 3)]
    public void 保存済みビューの全文検索を標準のDB検索に渡す(PleasanterDbms dbms, string predicate, int parameterCount)
    {
        const string settings = """
            {"SearchType":10,"GridColumns":["ResultId"],"Views":[{"Id":1,"Search":"aurora orbit or ねびゅら"}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 12, 0, "[]", "UTC"));
        var view = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        var query = new ReadQuery(dbms, null, readDatabaseTimeZone: true);
        var sql = query.ForView(PleasanterTable.Results, saved.Fields, view);
        var parameters = view.Parameters(TimeZoneInfo.Utc).ToArray();

        Assert.Contains(predicate, sql);
        Assert.DoesNotContain("aurora", sql);
        Assert.Equal(parameterCount, parameters.Length);
        if (dbms == PleasanterDbms.PostgreSql)
        {
            Assert.Equal("aurora orbit", parameters[0].Value);
        }
        else
        {
            Assert.Equal("(\"aurora\" or \"aurora*\")", parameters[0].Value);
            Assert.Contains("ネビュラ", Assert.IsType<string>(parameters[2].Value));
        }
    }

    [Fact]
    public void 読取り権限のない列を連結したタイトルでの検索を拒否する()
    {
        const string settings = """
            {"SearchType":30,"TitleColumns":["ClassA"],"GridColumns":["ResultId"],"Views":[{"Id":1,"Search":"aurora"}],
                "ReadColumnAccessControls":[{"ColumnName":"ClassA","Users":[201]}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Results, saved.Query);

        Assert.Throws<ArgumentException>(() => view.Authorize(settings, new(settings, 202, 0, "[]", 1)));
    }

    [Fact]
    public void 部分一致ではワイルドカードを含む語をリテラルとして検索する()
    {
        var search = new SavedSearch("q%_![x]", SavedSearchMode.PartialMatch);
        var plan = search.Compile(PleasanterDbms.SqlServer);

        Assert.Equal("%q!%!_!!![x]%", Assert.Single(plan.Values));
        Assert.Contains("LIKE @savedSearch0 ESCAPE '!'", plan.Predicate);
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, """encode(view_file."Bin", 'escape') %> @savedSearch0""")]
    [InlineData(PleasanterDbms.SqlServer, """CONTAINS(view_file."Bin", @savedSearch0)""")]
    public void 添付本文はレコードと閲覧可能な添付項目に紐づくファイルから検索する(PleasanterDbms dbms, string expression)
    {
        const string settings = """
            {"SearchType":10,"GridColumns":["ResultId"],"EditorColumns":["AttachmentsA","AttachmentsB","AttachmentsC"],
                "Views":[{"Id":7,"Search":"delivery"}],
                "ReadColumnAccessControls":[{"ColumnName":"AttachmentsB","Users":[201]},
                {"ColumnName":"AttachmentsC","RecordUsers":["Owner"]}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 7, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        var access = new ColumnReadAccess(settings, 202, 0, "[]", 1);
        view.Authorize(settings, access, saved.Grid, searchDocuments: true);
        var sql = new ReadQuery(dbms, "Custom.Schema", readDatabaseTimeZone: true)
            .ForView(PleasanterTable.Results, saved.Fields, view);

        Assert.Contains("""FROM "Custom.Schema"."Binaries" view_file""", sql);
        Assert.Contains("""view_file."ReferenceId" = view_item."ReferenceId" """.TrimEnd(), sql);
        Assert.Contains("""view_file."TenantId" = @tenant""", sql);
        Assert.Contains("""r."AttachmentsA" """.TrimEnd(), sql);
        Assert.Contains("""r."AttachmentsC" """.TrimEnd(), sql);
        Assert.Contains("""r."Owner" = @user""", sql);
        Assert.DoesNotContain("AttachmentsB", sql);
        Assert.Contains(expression, sql);
        Assert.DoesNotContain("/*ATTACHMENT_TABLE*/", sql);
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, false, 10)]
    [InlineData(PleasanterDbms.PostgreSql, true, 15)]
    [InlineData(PleasanterDbms.MySql, true, 10)]
    public void 対応する全文検索だけが添付本文を参照する(PleasanterDbms dbms, bool searchDocuments, int searchType)
    {
        var settings = $$"""
            {"SearchType":{{searchType}},"GridColumns":["ResultId"],"EditorColumns":["AttachmentsA"],
                "Views":[{"Id":7,"Search":"delivery"}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 7, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(dbms, PleasanterTable.Results, saved.Query);
        view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid, searchDocuments);

        Assert.Empty(view.AttachmentColumns);
        Assert.DoesNotContain("Binaries", new ReadQuery(dbms, null, readDatabaseTimeZone: true)
            .ForView(PleasanterTable.Results, saved.Fields, view));
    }

    [Theory]
    [InlineData("Today", "Asia/Tokyo", "2026-12-31T15:00:00Z", "2027-01-01T14:59:59Z")]
    [InlineData("Today", "America/Los_Angeles", "2026-12-31T08:00:00Z", "2027-01-01T07:59:59Z")]
    [InlineData("ThisMonth", "America/Los_Angeles", "2026-12-01T08:00:00Z", "2027-01-01T07:59:59Z")]
    [InlineData("ThisMonth", "Asia/Tokyo", "2026-12-31T15:00:00Z", "2027-01-31T14:59:59Z")]
    [InlineData("ThisYear", "America/Los_Angeles", "2026-01-01T08:00:00Z", "2027-01-01T07:59:59Z")]
    public void 年末年始でも利用者の暦で相対日付の範囲を決める(string value, string zone, string lower, string upper)
    {
        var now = new DateTimeOffset(2027, 1, 1, 2, 0, 0, TimeSpan.Zero);
        var condition = RelativeCondition("DateA", value, zone, now);

        Assert.Equal(PleasanterFilterOperator.Between, condition.Operator);
        Assert.Equal(Instant(lower), condition.Value);
        Assert.Equal(Instant(upper), condition.UpperValue);
    }

    [Theory]
    [InlineData("2026-03-08T17:00:00Z", "2026-03-08T05:00:00Z", "2026-03-09T03:59:59Z")]
    [InlineData("2026-11-01T17:00:00Z", "2026-11-01T04:00:00Z", "2026-11-02T04:59:59Z")]
    public void 夏時間の切替日も両端の時刻を個別に変換する(string now, string lower, string upper)
    {
        var condition = RelativeCondition("DateA", "Today", "America/New_York", Instant(now));

        Assert.Equal(Instant(lower), condition.Value);
        Assert.Equal(Instant(upper), condition.UpperValue);
    }

    [Theory]
    [InlineData("Ymd", "2026-03-09T04:00:00Z", "2026-03-10T03:59:58Z")]
    [InlineData("Ymdhm", "2026-03-08T05:00:00Z", "2026-03-09T03:59:58Z")]
    public void 完了日時の日付入力設定と期間末の設定を反映する(string format, string lower, string upper)
    {
        var condition = RelativeCondition("CompletionTime", "Today", "America/New_York",
            Instant("2026-03-08T17:00:00Z"), format, minimumTimeMilliseconds: 1001);

        Assert.Equal(Instant(lower), condition.Value);
        Assert.Equal(Instant(upper), condition.UpperValue);
    }

    private static PleasanterFilterValue RelativeCondition(string column, string value, string zone, DateTimeOffset now,
        string editorFormat = "Ymdhm", int minimumTimeMilliseconds = 3)
    {
        var settings = System.Text.Json.JsonSerializer.Serialize(new
        {
            GridColumns = new[] { "IssueId", column },
            Views = new[] { new { Id = 1, ColumnFilterHash = new Dictionary<string, string[]> { [column] = [value] } } },
            Columns = new[] { new { ColumnName = column, EditorFormat = editorFormat } }
        });
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 1, 12, 0,
            "[]", zone, now, minimumTimeMilliseconds));
        return Assert.Single(Assert.Single(saved.Query.Filters).AnyOf);
    }

    private static DateTimeOffset Instant(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
