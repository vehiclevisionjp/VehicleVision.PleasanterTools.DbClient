# PleasanterTools DB Client

Pleasanter の期限付きテーブル（`Issues`）と記録テーブル（`Results`）から、ログイン済み利用者に読取り権限があるレコードの ID、タイトル、作成日時、更新日時を取得する .NET 10 ライブラリです。PostgreSQL と SQL Server に対応します。

```csharp
using VehicleVision.PleasanterTools.DbClient;

// サーバーの起動時に作成して共有。例では PostgreSQL の読み取り専用接続を使用する。
var client = new PleasanterDbClient(
    PleasanterDbms.PostgreSql,
    () => readOnlyDataSource.CreateConnection(),
    [new PleasanterSite(tenantId, siteId, PleasanterTable.Results)]);

// リクエスト処理では、接続先の SessionLink などが検証した本人の ID を使う。
var page = await client.ReadPageAsync(
    new PleasanterUser(verifiedTenantId, verifiedUserId),
    siteId, afterId: 0, pageSize: 100, cancellationToken: cancellationToken);
```

SQL Server では `PleasanterDbms.SqlServer` と、プールが有効な未接続の `SqlConnection` を返す関数を渡します。スキーマの既定値は PostgreSQL が `public`、SQL Server が `dbo` です。SQL Server では互換性レベル 130 以上と `READ_COMMITTED_SNAPSHOT` が必要です。

## 日時のタイムゾーン

`CreatedTime` と `UpdatedTime` は UTC オフセット付きの `DateTimeOffset` です。`ReadPageAsync` の既定値 `PleasanterTimeZone.User` では `Users.TimeZone` を使い、未設定の利用者には DB のゾーンを使います。DB のゾーンで返すには `timeZone: PleasanterTimeZone.Database` を指定します。

PostgreSQL は接続セッションの `TimeZone`、SQL Server 2022 以降は `CURRENT_TIMEZONE_ID()` から取得します。旧バージョンの SQL Server では、クライアント作成時に `databaseTimeZone` を指定してください。保存された日時にオフセットがないため、通常は DB のゾーンを変換元に使います。過去の移行や書き込み側の設定により別のゾーンで保存されている場合は `storedTimeZone` を指定してください。

日付ごとの夏時間を反映します。保存元で秋の時計の巻き戻しにより時刻が重複する場合は標準時として解釈し、春の繰り上げで欠けた時刻や解決できないゾーン ID はエラーになります。

## 権限の適用範囲

- 呼び出し側で、本人確認済みセッションから接続先 DB に対応する `TenantId` と `UserId` を取得します。HTTP リクエストなどから受け取った ID は本人の証明になりません。DB の接続情報と許可サイト一覧はサーバーで保持します。
- 毎回 DB で利用者のテナント・無効・ロックアウトを確認します。有効な組織・グループ、利用者本人、全利用者に付与されたサイトまたはレコードの読取り権限を評価します。サイト権限は継承元を参照します。管理者特権だけで得られる閲覧や匿名公開は対象外です。
- 項目の読取り制御、サイト統合、サイト固有のサーバースクリプトが設定されたサイトからは結果を返しません。拡張 SQL・拡張サーバースクリプト・独自ビューなどで閲覧範囲を決めているサイトには Pleasanter API を使ってください。直結を許可するサイトでは、これらの仕組みを含めて運用側で確認してください。
- DB ロールには参照に必要な権限だけを付与してください。対象は `Users`、`Depts`、`Groups`、`GroupMembers`、`Sites`、`Permissions` と、利用する `Issues` または `Results` の参照列です。接続はアンビエントトランザクションの外で開きます。

## ページ取得

権限の確認とデータ取得を単一の SELECT で行います。次ページには `NextAfterId` を `afterId` として渡してください。権限はページごとに評価します。件数の事前集計を省き、設定したページサイズより 1 件だけ多く取得して次ページの有無を判定します。本番データでの応答時間は、DB との通信距離、対象レコード数、実行計画に依存します。

参照（2026-12-28） [Pleasanter のアクセス制御](https://pleasanter.org/ja/manual/users-guide/access-control/access-controls/) · [SQL Server のスナップショット設定](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-database-transact-sql-set-options) · [SQL Server の CURRENT_TIMEZONE_ID](https://learn.microsoft.com/en-us/sql/t-sql/functions/current-timezone-id-transact-sql) · [PostgreSQL のタイムゾーン設定](https://www.postgresql.org/docs/current/runtime-config-client.html)
