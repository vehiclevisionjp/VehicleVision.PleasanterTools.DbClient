# VehicleVision.PleasanterTools.Template

Pleasanter 向けツールを作るときの、社内用テンプレートリポジトリです。標準 Web API を叩く別アプリとして、C#／.NET 10 で作ります。

## 含まれるもの

- Pleasanter API クライアントは NuGet の `VehicleVision.PleasanterTools.DotNetClient` を使い、安全な `HttpClient` の組み方（`src/VehicleVision.PleasanterTools.Template.Core`）を示す
- 接続確認の CLI（`src/VehicleVision.PleasanterTools.Template.Cli`）
- 単体テスト（`tests/`）
- AI の事実確認用に Pleasanter 本体ソースを必要時だけ取得する仕組み（本体は Git 管理外）
- CI、CodeQL、依存の脆弱性検査、リリース（`.github/workflows/`）
- AI エージェント向けの共通指示（`.github/copilot-instructions.md`、`AGENTS.md`、`CLAUDE.md`）

## 使い方

接続確認の CLI を動かすには、接続先を環境変数で渡します。

```bash
export VVPT_PLEASANTER_BASE_URL=https://pleasanter.example.com
export VVPT_PLEASANTER_API_KEY=...
dotnet run --project src/VehicleVision.PleasanterTools.Template.Cli -- check
```

| 環境変数 | 内容 |
| --- | --- |
| `VVPT_PLEASANTER_BASE_URL` | 接続先の URL（必須。`http` はループバックだけ） |
| `VVPT_PLEASANTER_API_KEY` | API キー。`_API_KEY_FILE` とどちらか片方が必須 |
| `VVPT_PLEASANTER_API_KEY_FILE` | API キーを書いたファイルのパス（前後の空白・改行は除く） |
| `VVPT_PLEASANTER_ALLOW_INSECURE_HTTP` | `true` でループバック以外の `http` を許す |
| `VVPT_PLEASANTER_SERVER_VERSION` | 接続先の版（任意） |

| コマンド・オプション | 内容 |
| --- | --- |
| `check` | 接続を確認する |
| `completion <powershell\|bash\|zsh>` | タブ補完のスクリプトを出力する |
| `--json` | 結果を JSON 1 つで標準出力へ出す |
| `--help`・`--version` | 使い方・版を出す |

成功は標準出力の `[OK]`、失敗は標準エラーの `[ERROR]` で示します。
終了コードは 0（成功）、1（接続できないなどの失敗）、2（引数や環境変数の誤り）、130（中断）です。

### 互換性のない変更（次のリリース）

- 接続確認の結果は `Connected.`・`Connection failed.` から `[OK] Connected.`・`[ERROR] Connection failed.` に変わりました。
  失敗の行は標準エラーへ出ます
- 環境変数や引数の誤りを示す文言は、`[ERROR]` で始まる英語に変わりました
- 環境変数は次の新しい名前だけを読みます。旧名は読みません（エラーにもしません）

| 旧名 | 新名 |
| --- | --- |
| `PLEASANTER_BASE_URL` | `VVPT_PLEASANTER_BASE_URL` |
| `PLEASANTER_API_KEY` | `VVPT_PLEASANTER_API_KEY` |
| `PLEASANTER_SERVER_VERSION` | `VVPT_PLEASANTER_SERVER_VERSION` |
| `PLEASANTER_ALLOW_INSECURE_HTTP` | `VVPT_PLEASANTER_ALLOW_INSECURE_HTTP` |

新しいツールの作り方は [開発ガイド](_documents/開発ガイド.md) を参照してください。

## ライセンス

既定は **AGPL-3.0-or-later と商用ライセンスのデュアルライセンス**です。詳細は [ライセンスについて](LICENSING.md) を参照してください。

| | ライセンス | 想定する利用 |
| --- | --- | --- |
| A | [GNU AGPL v3 以降](LICENSE) | オープンソースとして利用・改変・再配布する場合 |
| B | [株式会社ピー・エム・シー ITソリューション事業部の商用ライセンス](LICENSE-COMMERCIAL.md) | AGPL の義務を負わずに利用したい場合（個別契約） |

この雛形から作るリポジトリも、この提供条件で始まります。作るときの確認事項は [ライセンス](_documents/ライセンス.md) を参照してください。依存のライセンスは [NOTICE](NOTICE) にあります。
