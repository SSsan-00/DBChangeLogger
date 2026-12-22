# 取得・再取得・幅広い差分の再検証（2026-12-22）

基準は PR #7 の `bba8ae0`。Windows x64、16 GB、SDK 9.0.313、.NET 9.0.15、Release。実行は逐次、測定時は `DOTNET_TieredCompilation=0`。実DB、接続設定、利用者の保存先、クリップボード、実Excelは使用していない。履歴ごとの検査範囲と未検証項目は [既存の監査](QUALITY-AUDIT.md)、前回の実DB測定は [Windows 検証記録](WINDOWS-VERIFICATION.md) を参照。前回の異なる条件の数値を今回の基準には使わない。

## 取得から再読込・比較まで

基準の Core と変更後の Core に同じ `GeneratedSessionRoundTrip` を適用。各側に独立した8列の生成リーダーを使用。整数、ゼロ埋めコード、小数、日時、真偽、NULLを含む備考、分類、版番号。主キー昇順。両側で金額と備考を更新（備考の大文字小文字だけDB間で異なる）、末尾を削除、1件追加。指定件数は**片側あたり**。各段階1回、表は基準 → 変更後、単位は秒 / 累積割当 MiB。割当は GC.GetTotalAllocatedBytes の区間差。

|行数 / DB|操作前取得|保存|復元|操作後取得|比較・XML検査|区間秒合計|ピーク MiB|
|---:|---:|---:|---:|---:|---:|---:|---:|
|1,000|0.315 / 0.66 → 0.158 / 0.60|0.190 / 0.70 → 0.447 / 1.67|0.068 / 1.25 → 0.189 / 1.25|0.009 / 0.28 → 0.006 / 0.20|0.338 / 0.44 → 0.376 / 0.44|0.919 → 1.176|65.8 → 66.6|
|300,000|3.594 / 198.64 → 1.579 / 199.51|1.492 / 0.95 → 2.158 / 1.03|3.470 / 182.84 → 3.973 / 182.82|1.151 / 82.94 → 0.564 / 57.00|0.330 / 0.44 → 0.180 / 0.44|10.037 → 8.454|457.7 → 461.7|
|3,000,000|21.642 / 2104.76 → 20.001 / 2104.80|18.229 / 3.21 → 22.097 / 3.29|41.326 / 2135.51 → 44.905 / 2135.53|19.616 / 855.28 → 9.972 / 582.16|0.968 / 0.45 → 0.414 / 0.45|101.781 → 97.388|4234 → 4234.3|

300万件の操作後取得は両側合計で約273 MiB（32%）割当減。ピーク常駐メモリ（最終区間までの Process.PeakWorkingSet64）はほぼ同じ。区間合計はわずかな短縮にとどまり、1,000件では増加。初回 JIT や GC、ディスク負荷を含む別プロセス各1回の実測で、速度保証には使えない。

取得は Engine.ReadRows を片側ずつ実行。v5 の Targets に両側を格納し、一時ファイルへ暗号化保存（鍵を DPAPI で保護）、参照を外して GC 後に復元。操作後は復元した操作前を渡した。保存前・復元後・操作後の全主キーと全列を期待値で検査（区間外）。比較には EvidenceWorkbook.Add / Finish と変更4件、不一致1件、XML型・色・プレビュー再読込の検査を含む。COUNT、DB処理・通信、両DB並行取得、UI時間は含まない。

保存JSONのエスケープを減らした試作は300万件で保存23.63秒、復元56.20秒。短縮を確認できず撤回。最終版は SessionStore に差分なし。暗号化・認証・一時ファイル置換、保存形式は維持した。

## 比較・出力

既存の MeasureCurrentComparisonAndWideExport を各1回予熱後に3回。sparse は30万行 × 16列で1,000行ごとに変更、wide は1,000行 × 300列で主キー以外の全列を old から new に更新。両側で同じ辞書を使用。compare は JSON 化込み。workflow は自動比較から XML、サマリー、プレビューまで。全署名が基準と一致（save の署名は暗号文の長さのみ）。

|区間|基準 ms（3回）|変更後 ms（3回）|割当中央値 MiB|
|---|---:|---:|---:|
|sparse-compare|169 / 113 / 108|120 / 133 / 104|0.72 → 0.59|
|wide-compare|392 / 502 / 462|368 / 159 / 184|21.65 → 21.24|
|wide-export|3015 / 3864 / 3603|1107 / 1103 / 831|462.64 → 462.64|
|wide-preview|6056 / 5965 / 5544|4375 / 10954 / 11119|231.23 → 194.84|
|wide-workflow|4270 / 4004 / 4412|1100 / 1083 / 792|529.31 → 480.12|
|wide-save|2159 / 1753 / 1487|1109 / 1310 / 994|0.09 → 0.09|

wide-workflow の中央値は 4.27 → 1.08 秒。反復値が多く隣接セル共有が効く。wide-preview の割当は約16%減ったが、中央値は 5.96 → 10.95 秒と悪化。sparse の中央値も増加。別プロセスでの3回だけから一貫した高速化は主張しない。

wide-preview を同じ1,000行 × 300列で下記と同じ交互方式で4組追試。基準 / 変更後の順に 3298 / 2593、3027 / 2683、5290 / 3537、3055 / 2984 ms。全回、基準のプレビュー署名 `D40B54262DC0DA5CF3B14A76B8AD4207D570397FB35EB1CDE9871069722F966B` と一致。中央値は 3.18 → 2.83 秒で、先の悪化は再現しなかった。

既存の100万行 × 6列、各側1,000件更新の比較3回の中央値（秒）は、業務キー 1.785 → 1.778、自動 0.069 → 0.052、キーなし 3.302 → 3.113。割当中央値（バイト）は順に 94,932,544 → 94,500,600、1,130,856 → 698,888、68,218,208 → 68,074,216。

### 追加の交互測定

一時ハーネスで同じプロセスに両 Core DLL を別々の AssemblyLoadContext で読み込み、各1回予熱後、基準先行・変更後先行を交互に6組。毎回 GC 後に計測し、全出力の JSON の SHA-256 を計時外で照合。全回一致。最後の2行はプレビュー単独の追試。

|対象|中央値 ms|割当中央値 B|変更後が短い組|
|---|---:|---:|---:|
|dense|11.00 → 9.52|513800 → 410536|3/6|
|workbook|170.30 → 66.47|46801368 → 46143688|6/6|
|keyless|41.28 → 20.92|2939760 → 2939800|6/6|
|tail|7.35 → 1.61|12872 → 12056|6/6|
|aligned|73.40 → 40.70|6270584 → 4270656|6/6|
|reverse|86.04 → 55.13|9758440 → 9758440|6/6|
|repeated|221.88 → 200.82|18999664 → 16108944|6/6|
|varied|285.64 → 241.28|20255744 → 20252768|4/6|

* dense は各側独立の240行 × 96列。主キーは6桁。行・列番号和を11で割った余りに応じて NULL、空、旧値を置き、余り4～10を更新。日本語、XML特殊文字、片側だけの差を含む。workbook は同じ条件で自動比較から Finish まで。varied はその XML を再読込。repeated は主キー以外を old → new とした XML を再読込。小さい表の追試では短縮したが、上の大きな表の遅延の原因は特定できない。
* keyless は5万行、2列の値（300周期、NULL または7周期）で重複を含み、無視列1列、後は逆順、変更0。tail は5万キー中最後の1件を置換した比較。aligned / reverse は5万行の DataTableReader（整数・小数・6種類の文字列）で操作前を渡した同順 / 逆順の再取得。逆順ではキー文字列の割当は減らない。

## 不変条件・反例と検査範囲

* 単一キーが ASCII 数字のみ（空文字を含む）なら既定の JSON 配列は `["` + 元の文字列 + `"]`。長さ、両端、内容がすべて一致した場合だけ既存キーを返す。数値化すると `01` と `1` が衝突し、位置だけで再利用すると並べ替えで誤る。複合キーやエスケープの要る文字は既定のシリアライザーで生成。GeneratedKeysMatchJson は区切り、制御文字、Unicode、壊れた先頭記号、逆順、重複を含め標準 JSON と照合。
* 主キーの辞書は読取中不変。後の辞書が ordinal のとき、カーソルを進めた各キーは前にもある。帰納的に既読の接頭部分に追加はない。最初の不一致は未読のまま残す。前 `[a,b]`、後 `[a,c]` は同件数でも c が追加。EveryOrderedSubset は4キーの前16部分集合 × 後65順列（空を含む）を差集合で検査。異なる比較子での多対一は既存の EqualRowCounts も検査。
* 主キーなしでは後の件数を A、追加候補を E とすると、残数を1減らせた回数は A−E。前 B 件の再走査で B−(A−E) 件を回収した時点で各残数は非負かつ総和0。辞書内の参照はその場の加減算だけに使う。前 `[x,x]`、後 `[x,y]` は同件数でも x が1件残る。既存の KeylessResidualCopies は無視列の違うコピーも含め、リストから1件ずつ消す参照実装と照合。
* 差分列の作業配列は並列候補抽出の完了後に使用し、該当部分だけコピー。片側がない場合の変更列は全対象列（全値 NULL でも同じ）。両側で変更列の並びが同じで重複がなければ、和集合は元の順序と一致。異なる場合、例えば PG が列2、SQL が列1なら 2,1 の順序を維持。各結果で「PG変更あり − SQL変更あり」を加算した総和は変更件数差。DenseChanges は列順を反転し、2～300列で旧全走査の結果とサマリーを照合。
* セルの開始・終了タグだけを直接連結し、値は必ず XmlWriter.WriteString で検査・エスケープ。固定タグの追記前に Flush。隣り合うセルで正規化後の文字列と色が同じ場合だけ不変の PreviewCell を共有。セル数、行配列、空行の区別は維持。ExcelLimitsApply は前後それぞれで表示変換後の UTF-16 長32,767 / 32,768 と、DB・操作を含む16,384 / 16,385列を検査。タブ1文字は表示で2文字になる。行上限は既存の単表・連結境界テストで検査。超過は拒否し切り捨てない。

以上は局所的な論証と有限の検査。全履歴の全不具合や全不変条件の形式証明ではない。保持方式は引き続きメモリ内。出力は変更セル数に応じて増え、Excelの行数内でもRAMが足りるとは限らない。公開 API・旧形式互換コード・UI を維持し、重複走査や一時割当の削減に限定。本体2ファイルの差分は +70 / −25 行。

## Windows での確認

* 通常テスト80件成功、失敗・スキップ0。段階コンパイル既定の `dotnet test Tests/Tests.csproj -c Release` でも80件成功、明示実行用12件スキップ。暗号化セッションの旧版、改ざん拒否、保存失敗時の旧ファイル保持、中断も含む。一時検証プログラムで基準と変更後の双方が保存した v5 を相手側で復元。XML、結果、制御文字・日本語・絵文字・7万字を含む値を JSON 全体で照合。
* 隔離コピーで1回1箇所だけ変更し、各テストの失敗を確認。旧キーの先頭検査を落とす → GeneratedKeysMatchJson、追加探索で先頭を飛ばす → EveryOrderedSubset、残数1で停止 → KeylessResidualCopies、差分列番号を0に固定 → DenseChanges、32,768文字を許す → ExcelLimitsApply。変異版は本体に適用していない。
* App と Configure の Release ビルドは警告・エラー0。Configure は同梱の空の例を一時コピーしビルド後に削除。通常テスト中の接続失敗検査は隔離コピーで架空の localhost ポート1のみ。実接続の成功・設定済み配布物は対象外。
* App のビルド出力と `Publish.ps1 -DemoOnly` の Windows ZIP 展開先から `DBChangeLogger.exe --demo` と `--demo-multi` を起動。非表示のため最初のウィンドウ検索と初期化中の検査は失敗。起動したプロセスのウィンドウを列挙し、ステータス表示を待って再検査。1表1件 / 2表2件、取得ボタン無効、コピー有効、正常終了を確認。描画の目視、DPI、通常起動、実際のコピー・貼付は未検証。
* 変更後に既存の `EVIDENCE_RUN_THREE_MILLION=1` / FourIndependentSnapshots も成功。操作前を再利用しない独立した4辞書で各300万行、比較・XML検査までのピーク 4,094.1 MiB。上の保存復元を含む実験とは別条件。

## 再現

基準側には今回の Tests/ThreeMillionTests.cs だけを適用し、Core は bba8ae0 のまま使用する。検証用クローンのルートで接続先・Excel の検証用環境変数を設定せず実行。以下は PowerShell の例。測定ファイルのパスは各版で別にする。

```powershell
$env:DOTNET_TieredCompilation='0'
$env:NuGetAudit='false'
New-Item -ItemType Directory -Force artifacts/tmp | Out-Null
$env:TEMP=$env:TMP="$PWD/artifacts/tmp"
dotnet test Tests/Tests.csproj -c Release --filter 'TestCategory!=Integration&TestCategory!=ExcelArtifact&TestCategory!=Performance&TestCategory!=HundredMillion'
foreach($n in 1000,300000,3000000) {
    $env:EVIDENCE_SESSION_ROWS="$n"
    dotnet test Tests -c Release --no-build --filter FullyQualifiedName~GeneratedSessionRoundTrip --logger 'console;verbosity=detailed'
}
Remove-Item Env:EVIDENCE_SESSION_ROWS
$env:EVIDENCE_BUSINESS_REPORT="$PWD/artifacts/business.json"
dotnet test Tests -c Release --no-build --filter FullyQualifiedName~MeasureMillionRowBusinessComparisonIncludingValidation
$env:EVIDENCE_TUNING_REPORT="$PWD/artifacts/wide.json"
# 変更後のみ EVIDENCE_TUNING_BASELINE に基準側 wide.json の絶対パスを指定
dotnet test Tests -c Release --no-build --filter FullyQualifiedName~MeasureCurrentComparisonAndWideExport
```
