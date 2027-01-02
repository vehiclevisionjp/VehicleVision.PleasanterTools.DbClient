# PleasanterTools DB Client

Pleasanter の期限付きテーブル（`Issues`）と記録テーブル（`Results`）から、ログイン済み利用者に読取り権限があるレコードを取得する .NET 10 ライブラリです。PostgreSQL、SQL Server、MySQL に対応します。

## インストール

.NET 10 プロジェクトのディレクトリで次のコマンドを実行します。[NuGet.org のパッケージページ](https://www.nuget.org/packages/VehicleVision.PleasanterTools.DbClient/0.1.1)

```sh
dotnet add package VehicleVision.PleasanterTools.DbClient --version 0.1.1
```

## 基本的な使い方

```csharp
using VehicleVision.PleasanterTools.DbClient;

// サーバーの起動時に作成して共有。例では PostgreSQL の読み取り専用接続を使用する。
var client = new PleasanterDbClient(
    PleasanterDbms.PostgreSql,
    () => readOnlyDataSource.CreateConnection(),
    [new PleasanterSite(tenantId, siteId, PleasanterTable.Results)],
    schema: "Implem.Pleasanter");

// リクエスト処理では、接続先の SessionLink などが検証した本人の ID を使う。
var page = await client.ReadPageAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, afterId: 0, pageSize: 100, cancellationToken: cancellationToken);
```

標準の PostgreSQL 構成では `schema: "Implem.Pleasanter"` を指定します。ドットを含めて一つのスキーマ名として扱います。省略時の既定値は `public` です。SQL Server では `PleasanterDbms.SqlServer` と、プールが有効な未接続の `SqlConnection` を返す関数を渡します。スキーマの既定値は `dbo` です。SQL Server では互換性レベル 130 以上と `READ_COMMITTED_SNAPSHOT` が必要です。

SQL Server の接続では `QUOTED_IDENTIFIER` を ON にしてください。今回検証した `Microsoft.Data.SqlClient` では接続時に ON です。独自の接続初期化を使う場合も、検索を実行するセッションで ON になるように設定してください。 [SQL Server の QUOTED_IDENTIFIER](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-quoted-identifier-transact-sql)

MySQL 8.0.21 以降では `PleasanterDbms.MySql` と、プールが有効な未接続の MySQL 接続を返す関数を渡します。スキーマを省略すると接続の既定データベースを使用します。権限とレコードを一貫したスナップショットで評価できるよう、InnoDB の通常の分離レベル（READ COMMITTED または REPEATABLE READ）で接続してください。

## 追加項目

```csharp
var page = await client.ReadPageAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, columns: ["ClassA", "Num001", "Date001"],
    cancellationToken: cancellationToken);
```

分類・数値・日付・説明・チェックを列名で指定できます。標準の ID、タイトル、作成日時、更新日時に加えて、指定した値が各レコードの `Fields` に入ります。型は順に `string`、`decimal`、`DateTimeOffset`、`string`、`bool` です。サイトのエディタまたは一覧設定にない列はキー自体を省き、設定済みだが値が NULL の列には `null` を入れます。

数値は標準 API の既定の応答形式に合わせて、列ごとの小数点以下桁数と端数処理を適用します。設定を省略した列は小数0桁で四捨五入します。 [Pleasanter の端数処理種類](https://pleasanter.org/ja/manual/managers-guide/manage-table/editor/editor-settings/advanced-settings/general/table-management-rounding-type/)

`Issues` と `Results` の実在する列と型を `INFORMATION_SCHEMA.COLUMNS` から確認します。初回の追加項目取得時にテーブルごとのメタデータを読み、クライアントの寿命中は再利用します。DB の項目を追加・削除した後はクライアントを再作成してください。存在しない列または型が違う列を指定するとエラーになります。DB の読み取り用ロールには、使用する追加項目の SELECT 権限も必要です。

## 日時のタイムゾーン

`CreatedTime` と `UpdatedTime` は UTC オフセット付きの `DateTimeOffset` です。`ReadPageAsync` の既定値 `PleasanterTimeZone.User` では `Users.TimeZone` を使い、未設定の利用者には DB のゾーンを使います。DB のゾーンで返すには `timeZone: PleasanterTimeZone.Database` を指定します。

PostgreSQL は接続セッションの `TimeZone`、SQL Server 2022 以降は `CURRENT_TIMEZONE_ID()` から取得します。旧バージョンの SQL Server では、クライアント作成時に `databaseTimeZone` を指定してください。保存された日時にオフセットがないため、通常は DB のゾーンを変換元に使います。過去の移行や書き込み側の設定により別のゾーンで保存されている場合は `storedTimeZone` を指定してください。

MySQL は接続セッションの `time_zone` を使います。名前付きゾーンと `+09:00` のような固定オフセットに対応します。セッションが `SYSTEM` でサーバーが UTC または GMT 以外の場合は、`databaseTimeZone` を明示してください。

日付ごとの夏時間を反映します。保存元で秋の時計の巻き戻しにより時刻が重複する場合は標準時として解釈し、春の繰り上げで欠けた時刻や解決できないゾーン ID はエラーになります。

## 権限の適用範囲

- 呼び出し側で、本人確認済みセッションから接続先 DB に対応する `TenantId` と `UserId` を取得します。HTTP リクエストなどから受け取った ID は本人の証明になりません。DB の接続情報と許可サイト一覧はサーバーで保持します。
- 毎回 DB で利用者のテナント・無効・ロックアウトを確認します。有効な組織・グループ、利用者本人、全利用者に付与されたサイトまたはレコードの読取り権限を評価します。サイト権限は継承元を参照します。管理者特権だけで得られる閲覧や匿名公開は対象外です。
- 項目の読取り制御は、利用者・有効な組織・有効なグループ・必要なサイト権限、または各レコードの管理者・担当者・作成者・更新者で評価します。必要なサイト権限が複数ある場合はすべて必要です。有効な許可条件のどれかを満たしたときに、値を返します。
- 閲覧権限のない標準項目は C# では `null` となり、JSON ではプロパティが省略されます。追加項目の拒否は `Fields` からキーを省略します。タイトルは DB に保存された単独の `Title` を返します。
- サイト統合、サイト固有のサーバースクリプトが設定されたサイトからは結果を返しません。拡張 SQL・拡張サーバースクリプト・独自ビューなどで閲覧範囲を決めているサイトには Pleasanter API を使ってください。直結を許可するサイトでは、これらの仕組みを含めて運用側で確認してください。
- DB ロールには参照に必要な権限だけを付与してください。対象は `Users`、`Depts`、`Groups`、`GroupMembers`、`Sites`、`Permissions` と、利用する `Issues` または `Results` の参照列です。列単位で付与している場合は、サイトの `LockedUser` とレコードの `Manager`、`Owner`、`Creator`、`Updator` の参照権限が必要です。接続はアンビエントトランザクションの外で開きます。

## ページ取得

一覧にはサイトの読取り権限が必要です。レコード単位の読取り権限だけを持つ利用者の一覧は `Status = PleasanterPageStatus.NotFound` で、`Records` は空です。閲覧できるサイトでページに含まれるレコードがない場合は `Status = PleasanterPageStatus.Ok` です。

権限の確認とデータ取得を単一の SELECT で行います。次ページには `NextAfterId` を `afterId` として渡してください。権限はページごとに評価します。件数の事前集計を省き、設定したページサイズより 1 件だけ多く取得して次ページの有無を判定します。本番データでの応答時間は、DB との通信距離、対象レコード数、実行計画に依存します。

レコード ID に読取り制御があるサイトでは、次ページの情報を `NextOffset` で返します。その値を `ReadPageAtOffsetAsync` の `offset` に渡し、同じ利用者・サイト・列指定で続きのページを取得してください。途中でレコードや権限が変わる場合、オフセットで取得するページの境界も変わります。

通常の一覧、列条件付きの一覧、保存済みビューの取得時に `includeTotalCount: true` を指定すると、閲覧権限と絞り込みを適用した一覧全体の件数を `TotalCount` に返します。ページの開始位置やサイズに関わらず同じ件数を返し、絞り込みに一致するレコードがなければ `0` を返します。ページ取得が拒否された場合と件数を指定していない場合は `null` です。 [標準 API のページング](https://pleasanter.org/ja/manual/FAQ/features-for-developers/faq-api-paging/)

### 絞り込みと並び替え

`ReadViewAsync` で標準 API の `View.ColumnFilterHash` と `View.ColumnSorterHash` に相当する列条件を指定できます。

```csharp
var view = new PleasanterView
{
    Filters =
    [
        new("Status", [new(PleasanterFilterOperator.Equal, 100)]),
        new("NumA",
        [
            new(PleasanterFilterOperator.Between, 10m, 50m),
            new(PleasanterFilterOperator.Equal, 100m)
        ])
    ],
    Sorts = [new("NumA", Descending: true), new("ResultId")]
};
var page = await client.ReadViewAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, view, columns: ["NumA"], cancellationToken: cancellationToken);
```

`Filters` の各条件は AND、同じ列の `AnyOf` は OR で適用します。範囲の境界は両端を含みます。文字列は完全一致・前方一致・部分一致、数値と日時は一致・上下限・範囲、チェック項目は真偽値で指定できます。日時条件にはオフセット付きの `DateTimeOffset` を渡します。対象は ID、タイトル、本文、状態、管理者、担当者、作成者、更新者、作成・更新日時、`Issues` の開始・完了日時、および有効な追加項目です。

`FilterGroups` で列間の AND・OR を組み合わせられます。グループ内の条件を OR にするには `MatchAny = true` を指定し、下位グループは `Groups` に入れます。各グループは既存の `Filters` と AND で結合します。列条件の `Negated = true` はその列の条件全体を否定します。空欄には `PleasanterFilterValue.Blank` を使います。複数選択の分類項目では `ContainsSelection` で選択肢単位の一致、`ExactSelections(...)` で選択順も含む完全一致を指定できます。

並び順は `Sorts` の指定順です。標準 API と同様に、未指定の更新日時とレコード ID を降順で補います。続きは同じ条件で `NextOffset` を渡してください。ケース比較や文字列順の結果は接続先 DB の照合順序に従います。タイトルの並び替えには `Items.ReferenceId` と `Items.Title` の SELECT 権限が必要です。

条件列は利用者が全レコードで読める項目に限ります。OR や否定を含む条件に閲覧できない列がある場合は一覧取得を拒否します。リンク先の項目や全文検索は、保存済みビューまたは `ReadViewJsonAsync` から指定できます。 [Pleasanter の列フィルタとソート](https://www.pleasanter.org/ja/manual/developers-guide/json-data-layout/api-view/)

### View JSON を指定した一覧取得

```csharp
var page = await client.ReadViewJsonAsync(
    new PleasanterUser(TenantId: 1, UserId: 42), siteId: 12345, viewJson: """
    {
      "GridColumns": ["ResultId", "Title", "Status"],
      "ColumnFilterHash": {"Status": [100, 200]},
      "ColumnSorterHash": {"Title": "asc"}
    }
    """);
```

標準 API のリクエストから `View` の内容だけを渡します。使用できるプロパティは `ColumnFilterHash`、`ColumnFilterSearchTypes`、`ColumnFilterNegatives`、`ColumnSorterHash`、`GridColumns`、`Search`、および `Incomplete`、`Own`、`NearCompletionTime`、`Delay`、`Overdue` です。指定に応じて `NextOffset` と `includeTotalCount` を使えます。

`savedViewId` を指定すると、閲覧可能な保存済みビューと組み合わせられます。リクエストと同じ名前の列条件や OR・AND グループを置き換え、残る保存済み条件は元の検索方式・否定と共に適用します。ソートはリクエストの順を先に適用し、重複しない保存済みのソートを続けます。リクエストに表示列または空白以外の検索語を指定すると、それぞれ保存済み設定を置き換えます。簡易フィルタはどちらかが有効なら適用します。同じ簡易フィルタが両方にある場合はリクエストの否定設定を使います。

結果は DbClient の `PleasanterPage` 形式です。応答形式の指定、セッションの引き継ぎ、任意 SQL・スクリプトなどの未対応プロパティや解釈できない値はエラーになります。表示列の省略時は保存済みビューまたはサイトの一覧設定を使います。リクエストで追加項目を表示するには、サイトの設定で有効にしてください。 [Pleasanter の View 仕様](https://www.pleasanter.org/ja/manual/developers-guide/json-data-layout/api-view/)

### 保存済みビュー

```csharp
var page = await client.ReadSavedViewAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, viewId: 7, cancellationToken: cancellationToken);
```

サイトに保存されたビューの列条件、並び順、一覧項目を使います。ビューに一覧項目の指定がなければサイトの一覧設定を使います。続きのページには同じビュー ID と `NextOffset` を指定します。サイトの読取り権限と、ビューの利用者・組織・グループ制限を確認します。サイトにビュー ID が存在しない場合と利用できない場合は `NotFound` を返します。

返す項目は、標準 API の `KeyValues` を列名と値の形式で取得したときの閲覧可能な一覧項目に対応します。数値は保存値を返し、日時は指定されたタイムゾーンで返します。ビューから外れた項目や権限がない項目は省略します。レコードごとに権限が変わる項目も対象です。DB の読取り用ロールには、ビューの表示・条件で参照する列の SELECT 権限が必要です。

レコードの管理者・担当者を条件とする項目制御では、ビューの一覧項目に含まれ、閲覧可能な管理者・担当者の値を使います。残作業量の表示には作業量と進捗率の SELECT 権限も必要です。

保存済みビューは上記の単独の列条件と複数列ソートに対応します。日付条件では固定日時に加え、「今日」(`Today`)、「今月」(`ThisMonth`)、「今年」(`ThisYear`) を指定できます。相対日付の境界は利用者の `Users.TimeZone` で判定します。返却時刻を `PleasanterTimeZone.Database` に切り替えた場合も、条件の評価には利用者のタイムゾーンを使います。

期間末は標準 API と同じように `Rds.MinimumTime` を差し引き、比較境界を秒単位に切り捨てます。Pleasanter 側の既定値 3 ミリ秒を変更している場合は、クライアント作成時に `RelativeDateMinimumTimeMilliseconds` に同じ値を設定してください。日付だけを入力する完了日時列では、標準 API と同じ翌日基準で保存時刻を照合します。

保存済みビューでは `or_`・`and_` のグループ、サイト設定で有効な `ColumnFilterNegatives`、空欄、複数選択の条件を読み取ります。空欄には文字列の NULL と空文字、複数選択の空配列も含めます。数値の空欄は NULL と、列が NULL 許容でない場合の 0 を含みます。履歴とセッションのフィルタを引き継ぐビューは標準 API を利用してください。 [Pleasanter の日付フィルタ](https://pleasanter.org/ja/manual/server-script-view-filters)

保存済みビューでは「未完了」と「自分」の簡易フィルタも使えます。期限付きテーブルでは「期限が近い」「遅延」「期限超過」にも対応します。「期限が近い」の基準日は利用者のタイムゾーンで求めます。「遅延」では予定の経過に対する進捗率を、「期限超過」では完了日時を、接続先 DB の現在時刻で評価します。簡易フィルタが使う列の読取り権限も必要です。

Pleasanter の `General.json` で `CompletionCode`（既定 900）、`NearCompletionTimeBeforeDays` または `NearCompletionTimeAfterDays`（既定は各 7 日）を変更した場合は、クライアントの `QuickFilterOptions` に同じ値を設定します。期限日数のサイト設定があればそちらを優先します。 [Pleasanter のレコードの検索](https://www.pleasanter.org/ja/manual/users-guide/table/record-authoring/data-analysis/table-record-search/) · [期限日数の設定](https://pleasanter.org/ja/manual/table-management-filter-near-completion-time)

MySQL で Pleasanter 1.5.10.0 が「期限が近い」の下限を月・日・年の順で SQL に渡す環境では、標準 API が設定範囲より古いレコードを含める場合があります。DbClient は日付型のパラメーターで範囲の両端を適用します。 [Pleasanter の期限フィルタ処理](https://github.com/Implem/Implem.Pleasanter/blob/c6d8974df84ab5ba6029aaf394f9613b3a4211cb/Implem.Pleasanter/Libraries/Settings/View.cs#L2043)

#### リンク項目

保存済みビューで他のテーブルを選択肢にした分類項目を表示・絞り込みできます。既定の返却値は、標準 API の `KeyValues` と `ApiColumnValueDisplayType = "Value"` に合わせたリンク先 ID です。単一選択は ID の文字列、複数選択は ID の JSON 配列を格納した文字列を返します。絞り込みはどちらの表示形式でもリンク元に保存した ID に適用します。 [リンクの設定](https://www.pleasanter.org/ja/manual/table-management-choices-text-link)

`PleasanterDbClient` の初期化時に `DisplayLinkTitles = true` を指定すると、一覧のリンク項目に Issues・Results のリンク先タイトルを表示します。リンク項目だけに標準 API の `Text` 形式を指定したときと同様に、複数選択は選択順のままコンマ区切りで表示します。タイトルを閲覧できない場合は保存された ID を使った表示になります。 [標準 API の表示形式](https://www.pleasanter.org/ja/manual/developers-guide/json-data-layout/api-view/api-view-apidatatype/)

保存済みビューのソータに単一選択のリンク項目を指定すると、表示形式にかかわらず、閲覧可能なリンク先タイトルで並び替えます。閲覧できないタイトルは空として扱い、後続のソータを適用します。これらのビューを読み取る DB ロールには、`Items.ReferenceId`、`SiteId`、`ReferenceType`、`Title` の SELECT 権限が必要です。タイトルに担当者などのレコード別読取り制御がある場合は、リンク先テーブルの対応する列も参照します。

#### リンク先テーブルの項目

保存済みビューで、単一選択の分類項目を順にたどる Issues・Results のリンク先の列を、一覧・フィルタ・ソータに指定できます。2 段なら `ClassB~12345-ClassD~12346,NumA` のように、標準 API と同じ項目名で返します。途中の各レコードと次のリンクに使う分類項目、最終レコードと対象項目を閲覧できる場合に、その値を返し、絞り込みや並び替えにも使います。閲覧できない値は一覧から省略します。数値・日時などの変換は既存の保存済みビューと同じです。 [一覧画面の項目の設定](https://www.pleasanter.org/ja/manual/table-management-grid-columns)

DB の読取り用ロールには、経路上の分類列に加え、`Links.SourceId`、`Links.DestinationId`、経路上のテーブルのレコード ID・サイト ID と参照する列の SELECT 権限が必要です。レコード内の担当者などを使う項目権限がある場合は、その担当者列も参照します。

複数選択の分類項目を含む経路も指定できます。この場合、該当項目の値は `Fields` に型付きの一覧として入ります。保存された選択順で各経路をたどり、リンク先で読める値だけを並べます。読める値が一つもない項目は省略します。列のフィルタは読める値のいずれかに一致すれば成立し、ソートは最初に読める値を使います。複数のリンク先が一致しても、一覧に返る元レコードは一件です。標準 API の一覧では複数選択リンク先の任意項目に値が入らないため、この取得方式は DbClient の拡張です。 [Pleasanter の複数選択リンク先を一覧に表示する際の制約](https://www.pleasanter.org/ja/manual/FAQ/grid/faq-do-not-show-destination-value/)

ビューに保存された検索キーワードは、テーブルの検索方式に従って既存の `Items` の検索データに適用します。全文検索を選んだテーブルでは PostgreSQL の `pg_trgm`、SQL Server の全文検索、MySQL の FULLTEXT インデックスが必要です。並び順や返却項目はビューに従います。

レコード検索には Pleasanter が作成した検索データを使います。項目の読取り権限や検索対象の設定を変更したら、Pleasanter で検索インデックスを再構築してください。DB の読み取り用ロールには `Items.ReferenceId` と、検索方式に応じて `Items.FullText` または `Items.Title` の参照権限が必要です。横断検索には Pleasanter の画面を利用してください。 [検索方式](https://www.pleasanter.org/ja/manual/managers-guide/manage-table/search/table-management-search-type/) · [検索データの設定](https://www.pleasanter.org/ja/manual/managers-guide/manage-table/search/fulltext-settings/)

#### 添付ファイルの本文検索

Pleasanter の `Search.json` で `SearchDocuments` を有効にしている場合は、DbClient の初期化時に `SearchDocuments = true` を指定します。対象は、検索方式を「フルテキスト」に設定したサイトの、閲覧可能な添付ファイル項目に保存されている DB 内のファイルです。同じレコードに複数の一致ファイルがあっても、一覧ではレコードを一度だけ返します。

ビューの表示項目に添付ファイル列がある場合は、閲覧できる項目のファイル名などのメタデータを JSON 文字列で返します。添付項目を閲覧できないユーザーの検索では、その添付ファイルの本文だけに含まれる語は一致条件から外れます。

SQL Server では `Binaries.Bin` の全文検索インデックスとファイル形式に対応するフィルターを使います。PostgreSQL では標準 API の実装と同じく、DB 内のバイナリのエスケープ文字列表現を `pg_trgm` で検索します。MySQL の標準 API と DbClient では、レコードの検索データが対象になります。 [Search.json](https://www.pleasanter.org/ja/manual/setup/parameters/search-json/)

読み取り用 DB ロールには、検索対象の添付ファイル列と `Binaries` の `ReferenceId`、`TenantId`、`BinaryType`、`Guid`、`Bin` の SELECT 権限が必要です。SQL Server では全文検索インデックスのキーである `Binaries.BinaryId` にも SELECT 権限が必要です。

## 個別取得

```csharp
var record = await client.ReadRecordAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, recordId, columns: ["ClassA", "NumA"],
    cancellationToken: cancellationToken);
```

サイトまたは対象レコードに読取り権限がある場合に、閲覧可能な項目を返します。対象サイトにレコードが存在しない場合や、閲覧できない場合は `null` を返します。HTTP API に組み込む場合は、一覧の `NotFound` と個別取得の `null` を HTTP 404 に対応させます。

### 添付ファイルの取得

```csharp
var attachment = await client.ReadAttachmentAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, fileGuid, cancellationToken);
```

対象は、接続を許可したサイトの現行レコードで、閲覧できる添付項目に登録されている DB 内のファイルです。ファイル名、サイズ、コンテンツタイプとバイト列を返します。存在しない GUID、差し替えられた添付、削除済みの添付、閲覧権限のないレコードや項目には `null` を返します。

ファイル本体はメモリに読み込みます。DB 外にあるファイルや本文・説明・コメントに貼り付けた画像には標準 API を、ストリーミングには Pleasanter のダウンロード機能を利用してください。DB ロールには添付項目の列と `Binaries` の `BinaryId`、`ReferenceId`、`TenantId`、`BinaryType`、`Guid`、`FileName`、`Size`、`ContentType`、`Bin` の SELECT 権限が必要です。 [Pleasanter の添付ファイル取得](https://pleasanter.org/ja/manual/developers-guide/api/table-operations/api-attachment-get/)

## 応答の表示形式

`ReadFormattedPageAsync` と `ReadFormattedRecordAsync` は、通常の型付きの結果に加えて、指定した形式の列を `ApiData` に返します。列を指定すると、その中で読み取れる列が `ApiData` に入ります。列を省略した通常一覧・個別取得では ID・タイトル・作成日時・更新日時を使い、保存済みビューではその一覧項目を使います。通常一覧では `view` に列条件、`savedViewId` に保存済みビュー ID を指定できます。

```csharp
var page = await client.ReadFormattedPageAsync(
    new(tenantId, userId), siteId,
    new()
    {
        Format = PleasanterResponseFormat.KeyValues,
        KeyDisplay = PleasanterKeyDisplay.LabelText,
        ValueDisplay = PleasanterValueDisplay.Text,
        ColumnOverrides = new Dictionary<string, PleasanterColumnDisplay>
        {
            ["NumA"] = new(PleasanterKeyDisplay.ColumnName, PleasanterValueDisplay.Value)
        }
    },
    columns: ["ResultId", "Title", "ClassA", "NumA", "Owner"]);
```

- `Item` は列名をキーとし、分類・数値・日付などの拡張項目を `ClassHash`・`NumHash`・`DateHash` などにまとめます。数値はサイトの設定で丸めます。元レコードから取得する列のデータを対象とし、リンク先項目や API の `ApiVersion`、`ItemTitle` は含めません。
- `KeyValues` のキーは列名かサイトで設定された表示名です。表示名が未設定の場合は列名を使い、同じキーの列が重なった場合は先に指定された閲覧可能な列を使います。値は `Value`（保存値）、`DisplayValue`（選択肢や利用者の表示名）、`Text`（単位や日付書式を含む文字列）から選びます。表示形式は列ごとに上書きできます。
- 数値の `Value` と `DisplayValue` は、既存の型付き `Fields` が丸められる場合も保存時の精度を返します。`Culture` に日付・数値の表示に使うカルチャを指定できます。空の日付の `Item` と日付項目の `Value` は標準 API と同じ既定日を返し、型付き `Fields` では `null` を維持します。`ApiData` の日時型はオフセットなしです。UTC の日時に標準 API が付ける `Z` はサーバーの設定により異なります。
- 静的な選択肢の表示に対応します。リンク先項目は保存済みビューの権限適用済みの値を使い、リンクや動的な選択肢の表示名を、この形式指定だけで取得することはできません。管理者・担当者・作成者・更新者を表示名で返す場合、接続の読取り用ロールに `Users.Name` の SELECT 権限が必要です。
- 閲覧権限のない列は形式に関わらず省略します。 [Pleasanter の ApiDataType](https://www.pleasanter.org/ja/manual/developers-guide/json-data-layout/api-view/api-view-apidatatype/)

## 変更履歴の取得

```csharp
var versions = await client.ReadRecordHistoryAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, recordId, PleasanterHistoryMode.NormalAndHistory,
    columns: ["ClassA", "NumA"], cancellationToken: cancellationToken);
```

`ReadRecordHistoryAsync` は個別レコード、`ReadHistoryAsync` はサイト内の変更履歴を取得します。`History` は過去版、`NormalAndHistory` は現行版と過去版を返します。各行は `IsCurrent` で現行版かどうかを示します。並び順は更新日時、レコード ID、版番号の降順です。続きは `NextOffset` を渡してください。閲覧できる現行レコードに過去版がなければ `History` は空のページを返します。 [標準 API のテーブル種類](https://pleasanter.org/ja/manual/developers-guide/script/script-api/script-api-get/)

履歴を取得するには、現在も同じサイト内の現行レコードが閲覧できる必要があります。個別取得はレコード単位の読取り権限でも利用できます。一覧にはサイトの読取り権限が必要です。対象が見つからない場合や閲覧できない場合は `NotFound` を返します。項目の判定に担当者などのレコード内の利用者が関わる場合は、現行版と該当する過去版の両方で許可される項目を返します。履歴の復元や削除済みのレコードの取得は対象外です。

DB の読取り用ロールには、現行テーブルの ID、サイト ID、版番号、担当者などの権限判定に使う列と、`Issues_history` または `Results_history` の対応する列・出力項目の SELECT 権限が必要です。

参照（2026-12-28） [Pleasanter のアクセス制御](https://pleasanter.org/ja/manual/users-guide/access-control/access-controls/) · [SQL Server のスナップショット設定](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-database-transact-sql-set-options) · [SQL Server の CURRENT_TIMEZONE_ID](https://learn.microsoft.com/en-us/sql/t-sql/functions/current-timezone-id-transact-sql) · [PostgreSQL のタイムゾーン設定](https://www.postgresql.org/docs/current/runtime-config-client.html)

参照（2026-12-28） [Pleasanter の項目拡張](https://pleasanter.org/ja/manual/products-info/enterprise-edition/columns-expansion/) · [PostgreSQL の COLUMNS](https://www.postgresql.org/docs/current/infoschema-columns.html) · [SQL Server の COLUMNS](https://learn.microsoft.com/en-us/sql/relational-databases/system-information-schema-views/columns-transact-sql) · [MySQL の COLUMNS](https://dev.mysql.com/doc/refman/8.0/en/information-schema-columns-table.html) · [MySQL の JSON_TABLE](https://dev.mysql.com/doc/refman/8.0/en/json-table-functions.html)

参照（2026-12-28） [Pleasanter の項目のアクセス制御](https://www.pleasanter.org/ja/manual/managers-guide/manage-table/column-access-control/)
