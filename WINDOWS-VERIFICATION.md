# Windows / Excel 確認記録

確認日: 2026-10-06（日本時間）

## 実機で確認した内容

- Windowsで起動し、日本語の画面と初期ボタン状態を確認。初回の手入力版では未入力時のエラーと操作復帰も確認。Windows認証版では接続入力欄を削除し、認証方式の表示と接続先未設定時の取得無効化を実機で確認。
- `App.exe --demo` で本番と同じ比較・描画・コピー処理を使用。実DBには接続していない。
- 更新・削除・追加・片側更新、NULLから空文字への更新を含む変更6件、不一致2件を画面で確認。変更なしと除外列のみの変更は出力されない。
- アプリの「エビデンスをコピー」→ExcelのA1→Ctrl+Vで通常貼り付けし、Excelからxlsxで保存。
- SpreadsheetMLの文字列型・文字列書式を使用。型を失うテキストやHTMLへのクリップボード自動変換は無効。
- 保存した28行・16列の表の407セルをMSTestで照合。すべて文字列型、文字列書式、期待する値と一致し、数式セルは0件。
- 黄色（変更）、赤色（不一致）、緑色（追加操作）、灰色（削除操作）、青色（ヘッダー）を確認し、xlsxの色も照合。
- `00123`、`12345678901234567890`、`2026-10-06`、`1E10`、`=1+1`、`+1+1`、`-1+1`、`=SUM(A1:A2)`、前後2文字の空白、日本語、特殊文字を保持。
- HTML方式では前後空白が削られたため、アプリのコピーをExcel専用のXML Spreadsheet方式へ変更。

検証ブック: `artifacts/excel-text-preserved.xlsx`。暗号化設定版でも貼り付け・保存を再確認し、`artifacts/excel-encrypted-settings.xlsx` を作成。

## 自動テスト

MSTestを使用。DB不要テスト11件と保存済みExcel検査1件。暗号化設定の復元、平文非露出、毎回異なる暗号文、破損・改ざん・不正設定・欠落ファイルの拒否を確認。Windows認証専用のテストは新方式のテストへ置き換えた。

```powershell
$env:EVIDENCE_EXCEL_FILE = 'C:\work\DbEvidence-Source\DbEvidence\artifacts\excel-text-preserved.xlsx'
dotnet test Tests/Tests.csproj --filter "TestCategory!=Integration"
```

実DB統合テストはMSTestへ移行したが、このWindows環境では再実行していない。実行には専用テストDBと `EVIDENCE_RUN_INTEGRATION=1` が必要。

## 表示仕様と制限

NULL・空文字・存在しない行は専用表示、改行・タブは `\n` / `\r` / `\t` 表示。これは比較結果を読めるようにする既存仕様。前後空白は置き換えずに保持する。

Excelの文字数・行数・列数の上限を超える場合は、途中で切り捨てずに出力を拒否する。列幅は貼り付け後に調整できる。

## 暗号化設定版の追加確認

- 設定なしの通常起動では取得ボタンが無効。
- 架空の接続文字列を暗号化した設定を同梱すると、入力なしで設定を読み込み取得ボタンが有効。DB接続操作は実行していない。
- 設定ありのWindows ZIPに connections.enc が入り、ソースZIPには実設定ソース・bin/obj・暗号化設定・架空パスワードが含まれないことを確認。
- 未入力の設定生成は一般化したエラーと終了コード1になり、設定ファイルを生成しない。
- Windows PowerShell 5.1でも配布スクリプトが動くようUTF-8 BOM付きで保存。
- 新版でExcelへ通常貼り付けし、xlsx保存後の407セルをMSTestで照合。

## 接続情報の共同利用要件

暗号化設定ファイルによる直接接続方式に変更。Configure/PrivateConnections.local.csで作成者が設定し、Publish.ps1で暗号化して同梱する。共有相手は入力せず同じDBを利用する。Windows認証は必須ではない。クライアントが復号するため、解析による取得は防げない。

実接続情報は未入力。今回の方式で実DBへの接続は未確認。過去の実DB統合テストとは区別する。

## 大規模テーブル向け改善（2026-10-06）

MSTestの通常・Excelファイル検査17件が成功。旧比較とのランダムデータ照合（列順違い・片側追加／削除・NULL・空文字・除外列）、パラメーター検索、全件COUNT、比較・表生成のキャンセルを検査。

300万行×16列、変更3000キーの合成データでは、旧比較49.140秒・比較中割り当て16467.0 MiB、新比較1.405秒・4.3 MiB。約34.97倍。実DBの取得・通信・スナップショット保持メモリ・Excel貼り付けは含まない。同一の読み取り専用データをDB間で共有した比較用ベンチマークで、実DB全体の所要時間を保証する数値ではない。測定レポート: artifacts/performance-3000000.txt。

検索条件、常時の対象件数表示、手動の中断ボタンを追加。件数で自動中断する仕組みは採用していない。正確な件数の確認自体に時間がかかる場合もあり、その間も中断可能。実DBでの条件検索・COUNT・取得中断はこの環境では未確認。専用DB統合テストへ確認項目を追加したが、未実行。

新版Windowsデモで検索条件・中断ボタン・PG/SQL Serverの前後それぞれ7件の表示を確認。XML直接生成版をExcelに通常貼り付けし、artifacts/excel-large-table-version.xlsxとして保存。MSTestで407セルの値・文字列型・文字列書式・色・数式セル0件を再確認。

## 1億件分割比較の追加調整

通常のMSTest18件が成功。100万件×100バッチで1億件の異なる主キーを実測し、比較合計32.764秒→21.519秒。列位置の事前計算とDB別走査の最大2並列化を適用。条件と限界はBENCHMARK-100M.mdを参照。実DBの全件取得や1億件同時保持の検証ではない。


## 2026-10-07: 状態復元・単一起動・操作後のみの出力

- EXEを再実行すると2つ目のプロセスは終了し、既存の画面1つだけが残ることを確認。
- 入力した取得列・検索列・先頭ゼロ付きの値が終了・再起動後に復元されることを実画面で確認。操作前スナップショット・結果の保存と読み戻し、改ざんの拒否はMSTestで確認。実DB取得後の再起動は接続未設定のため未検証。
- ローカル状態はユーザー固有のDPAPIで保護した鍵で暗号化し、圧縮・ストリーム保存・HMAC検証・原子的な置換を行う。
- Excelへの通常貼り付けと output-format-sample-after-only.xlsx 保存を確認。データ11行は操作後のみで、変更なしのDB側の行を除く。削除は主キーと行なし表示を残す。旧サンプルは変更していない。

## 2026-10-07: 最終値判定・操作色・候補ジャンプ・コンパクトな画面

- 更新前や更新した列が違っても操作後が同じなら一致。変更していない取得列の差も判定する。両DBの変更行数が違う場合は、サマリーも不一致、最終判定は除外列を含め全列×。
- レコードの更新セルは黄色、追加は水色、削除は灰色。不一致でレコードセルを赤くしない。判定行だけに緑の◯／赤の×を使用。
- 実際のFilterRowと300列＋RegisterDate／UpdateDate／AdminUserの検証画面で、部分一致の候補移動、上下キー、Enter、Esc、Backspace、未知の列名の拒否を確認。一覧は絞り込まない。検索列の「選択」ボタンを削除。取得列・除外列のチェック一覧は維持。
- ボタンの番号を除去。取得列・除外列の幅、条件行の高さとラベルを揃え、追跡対象の入力欄を広げた。結果なしの領域を非表示、結果ありの表は行数に合わせて高さを調整。
- 通常MSTest31件成功。Excelで--demo-multiのコピー→A1へCtrl+V→xlsx保存を確認。11行・2表・末尾判定2行、38セルの値・文字列型・文字列書式・色、数式0件をExcelArtifactのMSTestで照合。
- 保存例: C:/work/DbEvidence/outputs/verification-20261007/latest-evidence.xlsx。実DBの取得・接続・統合テストおよび1億件ベンチマークは今回再実行していない。

複数テーブルのExcel検査は、`EVIDENCE_EXCEL_FILE` に保存したxlsx、`EVIDENCE_EXCEL_MULTI=1` を設定して `dotnet test Tests/Tests.csproj --filter "TestCategory=ExcelArtifact"` を実行する。

## 2026-10-08: 追跡対象の件数に応じた高さ

一覧を1～8行の範囲で件数に合わせて伸縮させ、追加・更新／削除ボタンを一覧の下へ移した。8件を超えた場合は縦スクロール、長いテーブル名は横スクロールを使用し、その分の高さも確保する。Windowsデモで追跡対象1件・2件の一覧が全行表示され、枠の余分な空白が減ることを確認。

追加一致・削除一致・更新位置が違うが最終値は一致の3サンプルを実際のEngine.Compare/Renderで生成した。各xlsxの値、文字列型、文字列書式、操作色と判定色、数式がないことを照合し、3表のレンダリングを確認。以前のlatest-evidence.xlsxのC10/D10に格納された13は、sharedStrings.xml内の空文字の参照番号であり、レコード値ではない。

## 2026-10-08: 削除行の主キーも行なしに統一

削除行の全レコードセルを「〈行なし〉」に統一。DB名と操作欄は維持し、内部の主キーによる比較・判定は変更していない。MSTestで主キーを含めた全列の行なし表示を確認し、削除一致のxlsxサンプルを再作成した。以前のサンプルファイルは上書きしていない。

## 2026-10-08: 業務キー対応・定義からの検索値変換

- Release版MSTestは41件成功。専用PostgreSQL／SQL Server LocalDBの統合テストを含み、主キーなし・採番ID相違・NULL／重複の拒否を検証。別途100万行の業務キー比較ベンチマークも成功（COMPARISON-KEYS.md参照）。
- Windows実画面で「文字列／数値」の選択欄がないことを確認。日時列registeredに `>= 2026-10-08` を指定し、両DBで2件取得できた。
- PGのID=123/124、SQL ServerのID=987/988を、order_no＋lineで対応付け、idをDB間判定から除外。両DBのamountを2行更新し、結果2行が一致になることを確認。
- 実アプリからExcelへ通常貼り付けし、business-evidence.xlsxを保存。00123と=1+1は文字列のまま、数式セル0件。更新amountセルの黄色（FFF2CC）と末尾1行の判定◯の緑（E2F0D9）、idの除外をxlsx内部でも確認。
- 終了・再起動後に業務キー設定・日時検索条件・前後の各2件の取得データ・一致2行の結果が復元された。検証前の利用者セッションを退避・復元し、今回の一時テーブルだけを削除した。
- ローカル確認ファイル: C:/work/DbEvidence/outputs/business-keys-20261008/business-evidence.xlsx、restored-ui.png。接続設定は公開物に含めない。

## 2026-10-08: 設定なしの自動対応

- Release版MSTest45件成功。専用PostgreSQL／SQL Server LocalDBで、独自採番の主キー・date・rowversionが異なる更新2行を設定なしで対応付け、該当3列が×、他の列が◯になることを確認。候補重複と削除の判定も検証し、一時テーブルはテスト終了時に削除した。
- 自動対応は主キー・日時・rowversionを照合材料から外すが、値の判定からは外さない。同じ操作種別・残りの値の完全一致・候補が両側1行ずつの場合だけ対応する。曖昧な候補は全対象列×。日時以外の値も異なる行の類似度による推測は行わない。
- 自動対応の100万行・1000更新ベンチマークは中央値約0.31秒、比較中割り当て約2.24 MiB。DB取得・出力を含まない（COMPARISON-KEYS.md参照）。
- Windows x64自己完結ビルド成功。実画面で既存のテーブル選択・追跡対象を復元し、未取得の標準設定が自動対応に移行すること、比較設定で自動対応が初期選択されていること、主キー・手動列指定への切替欄とレイアウトを確認。保存済みの取得・結果は旧方式を保つ。
- 今回はExcelへの実貼り付けを再実行していない。SpreadsheetMLの列別◯／×・色・自動対応の説明行・削除の全列行なし表示はMSTestで検証した。

## 2026-10-08: 比較設定の撤去・主キーなしの自動比較

- 比較設定ボタン・説明欄・ダイアログを削除。主キーのないテーブルも選択・取得できる。設定のみのWindows画面は900×380で、余った結果領域は非表示。
- Release版MSTest49件成功。主キーなしの重複・NULL行、列順の違い、曖昧な行対応、旧保存状態の読み戻し、専用PostgreSQL／SQL Server LocalDBでの取得・更新を検証。対応が決まらない更新は削除＋追加として残し、判定を×にする。
- Windows実画面で主キーなしの一時テーブルを両DBから4件ずつ取得。うち2件を更新し、更新2行・変更列amount・不一致2件の表示を確認。採番IDと日付は値が異なるため×、nameとamountは◯であることをMSTestでも確認。
- 主キーなし100万行・1000更新の合成データ比較は3回測定の中央値約2.36秒、比較中割り当て約188.3 MiB。DB取得・保存・Excel出力を含まない。詳細はCOMPARISON-KEYS.md。
- Windows x64自己完結ビルド成功。新版EXEを配置し、検証前の利用者セッションを復元。一時テーブルだけを削除した。確認画面: C:/work/DbEvidence/outputs/keyless-20261008/keyless-ui.png。
- 今回はExcelへの実貼り付けを再実行していない。文字列型・色・末尾1行の列別判定・削除の全列行なし表示は既存と追加のMSTestで確認。

## 2026-10-08: 曖昧な更新の削除・追加への分割を撤去

- 主キーなしで前後対応が決まらない行も、件数が重なる分は更新として操作後の行だけを出力する。更新前の値は割り当てず、全判定対象セルを黄色・判定を×とする。残った件数差だけを追加または削除として表示する。
- 実DBを含むRelease版MSTest49件成功。対応候補が競合する2行、NULLの重複2行、全列が変わる2行がいずれも更新2行になること、件数差の追加・削除、出力値・黄色・末尾の×を確認。主キーのあるテーブルの表示は維持する。
- Windows x64自己完結ビルド成功。UI構成の変更はなく、今回のExcel実貼り付け・画面でのDB操作検証は再実行していない。

## 2026-10-08: 自動ソートと位置ごとの列別判定

- ソート列を変更行から自動選択し、両DBを同じ規則で並べて1行目同士・2行目同士を比較する方式へ変更。重複候補や主キーなしの更新も、操作後の値を列単位で判定する。
- 表上部の説明は「ソート: 列名」または「ソート: 列名 → 列名」。自動・昇順・NULL先頭・要確認の文言は出力しない。NULLと空文字は区別し、数値は型に応じて並べる。
- 実DBを含むRelease版MSTest50件成功。複数列・単一列・NULL・空文字・数値2と10・重複・更新済みのソート候補・取得順の相違・列ごとの判定を確認。専用DBの検証用テーブルは終了時に削除した。
- 100万行・6列・1000更新の合成データ比較は、主キーあり自動ソートで中央値約0.27秒、主キーなしで約2.09秒・比較中割り当て約187.5 MiB。DB取得・保存・Excel貼り付けを含まない。レポート: artifacts/automatic-sort-1000000.json。
- Windows x64自己完結ビルドを確認。Excelの実貼り付けは今回再実行していない。コピー用SpreadsheetMLのソート説明、順序、黄色、末尾1行の◯／×はMSTestで確認。

## 2026-10-09: ソートの省略と最大3列への制限

- 双方の変更行が1行以下ならソート列の選択・並べ替え・ソート説明行を省略。片側0行・双方0行にも適用する。複数行は最大3列で止め、残る同順位は既存の操作種別・取得値による補助比較で並べる。
- 実DBを含むRelease版MSTest51件成功。400列・16行・4列の組み合わせで識別する検証データでも選択は3列に止まり、取得順が逆の両DBで一致することを確認。1行以下のソート行非表示と列別判定も検証した。Excel上限の行数計算も表示の有無に合わせた。
- Windows x64自己完結ビルド成功。今回のExcel実貼り付けと100万行ベンチマークは再実行していない。

## 2026-10-10: コピー内容と同じ結果プレビュー

- 従来の要約グリッドを、コピー用SpreadsheetMLを直接読み取る表へ変更。値・行順・操作色・末尾の列別判定・説明行・複数表の空行を共用する。保存済みXMLも同じ処理で表示する。
- セルはVirtualModeで表示範囲だけ描画し、XMLの読み取りはUIスレッド外で行う。説明行は横幅全体へ描画し、数百列は横スクロールする。結果なしの領域は従来通り非表示。表示用の値はRAMに保持する。
- 実DBを含むRelease版MSTest52件成功。複数テーブル・全操作・NULL・空文字・先頭ゼロ・数式に見える文字列・400列を検証し、プレビュー全セルの値と色をコピー用XMLと照合した。
- Windows x64自己完結ビルド成功。2テーブルの検証画面で更新の黄色、一致の緑、片側更新の空欄行と不一致の赤、縦スクロールを確認。
- Excelの新規検証ブックは作成できたが、画面取得が `window capture timed out: timed out waiting on channel` で2回失敗したため、実貼り付けは未確認。今回はクリップボードXMLとプレビューの一致をMSTestで確認した。

## 各DB 300万件の再検証（.NET 9 x64、Release）

主キー付き8列の表を使い、操作前後とも各DB 3,000,000件を全件保持します。金額の更新（id=2）、大文字小文字だけが異なる更新（4、PG は `Test`、SQL は `TEST`）、削除（3,000,000）、追加（3,000,001）を行います。全キー・全列を期待値と照合し、変更4件、不一致1件、Excel 用 XML の文字列型、先頭ゼロ、色、プレビュー再読込を検査します。Excel 本体への貼り付けは含みません。メモリは列幅・値の種類・対象表数・変更件数に依存します。Excel の上限は従来どおりです。

### 逐次生成するリーダーでの検査

DB 接続は不要です。操作前の辞書や行配列を渡さずに4回読み取ります。通常のテストでは同じ検査を各1,000件で行います。

```powershell
$env:EVIDENCE_RUN_THREE_MILLION = '1'
try {
    dotnet test Tests/Tests.csproj -c Release --filter FullyQualifiedName~ThreeMillionTests.FourIndependentSnapshots --logger "console;verbosity=detailed"
} finally {
    Remove-Item Env:EVIDENCE_RUN_THREE_MILLION
}
```

Windows x64、SDK 9.0.313 での観測値です。最初の取得の割り当ては `4152519` の 1,157.2 MiB から 1,052.0 MiB、4回の取得から比較・XML 検査までのテストプロセスのピーク常駐メモリは 4,445.2 MiB から 4,074.6 MiB でした。XML の型と金額の検査を追加して再実行したところ、変更版はそれぞれ 1,053.0 MiB、4,130.3 MiB でした。全行の期待値照合はこの計測の後に実施しました。DB 通信やセッションの保存・復元は含みません。

初期予約の COUNT ヒントは従来どおり最大100万件です。実際に100万件を超えた場合に限り、100万超～300万件のヒントで行辞書と対応列の重複検査用集合を拡張します。件数がずれても読み取りを打ち切りません。文字列は列ごとに直近の非 NULL 値と完全一致するときだけ共有します。操作前の再利用は従来どおり主キーと値を照合します。

### 隔離 PostgreSQL と SQL Server LocalDB での検査

当初のサンドボックスでは新規 LocalDB インスタンスの作成時にレジストリへのアクセスが拒否されました。後続の隔離実機試験で両実DBの通し検証に成功しました（追試を参照）。既存インスタンスは使用していません。別途、一時ハーネスで PostgreSQL 16.15 の新規クラスタと SQL 側の生成リーダーを組み合わせ、各300万件の操作前取得・DPAPI 保存・復元・操作後取得・全行照合・比較・XML 検査に成功しました。PG 取得は操作前31.59秒、操作後43.56秒、両側の保存23.86秒、復元72.14秒、比較と XML 検査2.07秒、テストプロセスのピーク常駐メモリは4,211.7 MiB でした。この部分計測は各側を順に取得した1回の実測です。

Windows の同じユーザーで、新規の一時クラスタと新規の名前付き LocalDB インスタンスだけを使用します。既存インスタンス・業務 DB・アプリの保存先は使用しません。テストは専用 DB 内に一意の表を作り、`TableCatalog`、`AutomaticSpecs`、両側の `CountRows` と `CapturePair`、v5 の `SessionStore.Save/Load`（DPAPI）、変更後の再取得、`EvidenceWorkbook.Add/Finish`、`Engine.ReadPreview` を通します。保存前と復元後にも全行を確認します。

以下は PowerShell 7.4 以降の新しいセッションでの実行例です。PostgreSQL の bin、SqlLocalDB、sqlcmd が使用可能な専用環境で、空いているループバックポートを選びます。初期化や起動に失敗した場合はテストを中止してください。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:EVIDENCE_3M_ID = [guid]::NewGuid().ToString('N')
$env:EVIDENCE_3M_PORT = '58439'
$env:EVIDENCE_3M_PASSWORD = [guid]::NewGuid().ToString('N')
$db = "dbcl3m_$env:EVIDENCE_3M_ID"
$root = (New-Item -ItemType Directory -Path "artifacts/$db").FullName
$cluster = Join-Path $root 'pg'
$created = $false
$started = $false
try {
    Set-Content -LiteralPath "$root/pw" -Value $env:EVIDENCE_3M_PASSWORD -Encoding ascii
    initdb -D $cluster -U $db -A scram-sha-256 --no-locale -E UTF8 --pwfile="$root/pw"
    Remove-Item -LiteralPath "$root/pw"
    pg_ctl -D $cluster -l "$root/pg.log" -o "-h 127.0.0.1 -p $env:EVIDENCE_3M_PORT" -w start
    $started = $true
    $env:PGPASSWORD = $env:EVIDENCE_3M_PASSWORD
    createdb -w -h 127.0.0.1 -p $env:EVIDENCE_3M_PORT -U $db $db
    SqlLocalDB create $db
    $created = $true
    SqlLocalDB start $db
    $dir = $root.Replace("'", "''")
    sqlcmd -S "(localdb)\$db" -E -C -b -Q "CREATE DATABASE [$db] ON (NAME=dbcl, FILENAME=N'$dir\test.mdf') LOG ON (NAME=dbcl_log, FILENAME=N'$dir\test.ldf')"
    dotnet test Tests/Tests.csproj -c Release --filter FullyQualifiedName~ThreeMillionTests.IsolatedDatabaseRoundTrip --logger "console;verbosity=detailed"
} finally {
    Remove-Item Env:PGPASSWORD,Env:EVIDENCE_3M_ID,Env:EVIDENCE_3M_PORT,Env:EVIDENCE_3M_PASSWORD -ErrorAction SilentlyContinue
    try {
        if ($created) {
            SqlLocalDB stop $db
            SqlLocalDB delete $db
        }
    } finally {
        if ($started) { pg_ctl -D $cluster -m fast -w stop }
    }
}
```

停止を確認してから、今回作成した `$root` のみを削除してください。両実DBの通し検証にはこのテストの成功が必要です。

### 両実DBでの通し検証（2026-12-22 追試）

Windows 11 x64、SDK 9.0.313、RAM 16 GB、PostgreSQL 16.15、SQL Server LocalDB 17.0.4025.3。新規の隔離DBだけを使用し、業務DBには接続していません。各DB 3,000,000件×8列を操作前・操作後に取得しました。候補版の `ThreeMillionTests.IsolatedDatabaseRoundTrip` は成功（3分19秒）。TableCatalog、全行全列の期待値照合、v5 DPAPI保存・復元、変更4件（更新2、削除1、追加1、うち不一致1）、XMLの文字列型・先頭ゼロ・色・プレビュー再読込を確認しました。

| 段階 | 現行main 4152519 | 候補版 |
|---|---:|---:|
| 操作前取得累積割当量 | 2489.3 MiB | 2277.1 MiB |
| 操作前取得 | 48.46秒 | 38.17秒 |
| 暗号化保存 | 21.72秒 | 17.95秒 |
| 復元 | 62.24秒 | 38.34秒 |
| 操作後取得 | 110.69秒 | 22.79秒 |
| 比較とXML | 1.59秒 | 1.02秒 |
| テストプロセスのピーク常駐メモリ | 2340.8 MiB | 2349.0 MiB |

両方とも1回ずつの実測。基準版は直前の100万件検証用ハーネスを300万件に設定し変更1件・全行指紋照合、候補版は変更4件・期待値照合とCountRowsを取得段階に含めています。基準版は他のテストも並行実行されていたため、時間・ピークメモリの差を製品の高速化率とは解釈しません。初回取得の累積割当量は約8.5%少なく、全件保持および比較・暗号化形式は維持されています。実Excelへの貼り付け、列数や長大値が異なる全テーブル、数百万件の変更すべてを1シートに出力することは検証範囲外です。


## 2026-12-22: 各DB 100万件の取得から保存・復元・比較まで（ローカル実DB）

Windows 11 x64 / .NET SDK 9.0.313 / runtime 9.0.15 / RAM 16 GB / PostgreSQL 16.15 / SQL Server LocalDB 17.0.4025.3。ベースラインは main `582fd0e`。業務DBや利用者の保存データは使用していない。

専用の一時テーブルに主キー付き100万行×8列をDBごとに生成した。アプリと同じ `CountRows`、`CapturePair`、`SessionStore.Save/Load`、`EvidenceWorkbook.Add/Finish` を使用。取得した操作前の各100万行を保存し、復元後の全列・全行を主キー順で照合した。両DBの同じ1件を更新後、再取得を各100万件行い、更新1件、一致判定、Excel用XMLのプレビュー再読込を確認した。

| 段階 | main | 改修版 |
|---|---:|---:|
| 操作前の両DB取得での割り当て量 | 892.3 MiB | 737.9 MiB |
| 保存済みセッションの復元での割り当て量 | 1,354.9 MiB | 647.8 MiB |
| 操作後の両DB取得での割り当て量 | 886.9 MiB | 476.6 MiB |
| テストプロセス全体のピーク常駐メモリ | 1,284.0 MiB | 805.0 MiB |

1回ずつの実測。各段階の時間は順に操作前取得24.24→22.86秒、復元18.92→15.51秒、操作後取得15.77→13.10秒。別処理の負荷やDBキャッシュの影響を分離していないため、速度改善の保証には使わない。割り当て量とピーク常駐メモリは別指標。実Excelへの貼り付け・業務DBの通信・広い列構成は未検証。全レコードのメモリ保持と従来のExcel出力上限は維持した。
