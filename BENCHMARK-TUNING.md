# 比較・出力ベンチマーク

## 2026-12-22　保存XMLからの復元（ea5a41d → 第1段階）

Windows x64、SDK 9.0.313、.NET 9.0.15、Release。A は元の Core、B は ReadPreview の変更のみ。XmlReader と設定、Data 読取、Style 部分木と出力側を維持。ノードの種類と名前は一度取得し、行バッファは ToArray で確定後に再利用。直前と同じ StyleID の辞書検索を省き、Style が現れると再検索する。

一時コンソール artifacts/bench（net9.0、Core 参照）で Tests/LargeTableTests.cs の MeasureCurrentComparisonAndWideExport の wide だけを使用。各版で `dotnet build artifacts/bench -c Release --no-restore` 後、出力ディレクトリを artifacts/A、B にコピー。下記は実行順。1組目はプロセスが一部重複した予備値。2・3組目は順次実行したが、ビルドや他の検査と負荷が重なった。

```powershell
$env:DOTNET_TieredCompilation='0'
foreach($id in 'A1','B1','B2','A2','A3','B3'){ dotnet "artifacts/$($id[0])/bench.dll" }
```

各DB同一入力、1,000行×300列、全行更新。Compare と Render(...,true) は計時外。既存の MeasureResult と同様に1回予熱、各回 GC.Collect / WaitForPendingFinalizers / Collect 後、Engine.ReadPreview(xml) だけを Stopwatch と GC.GetTotalAllocatedBytes(true) の差で測定。毎回、予熱時の PreviewSignature と照合。全プロセスで UTF-8 XML と全プレビューJSONの SHA-256 は順に `EC83F07EA73799E8D53195BCFAF3D08EB6DAEC72AD0B2B27CC24FDEFBF3D49C6`、`D40B54262DC0DA5CF3B14A76B8AD4207D570397FB35EB1CDE9871069722F966B`。

|順|ms（3回）|累積割当 B（同順）|
|---|---|---|
|A1|10152.49, 27106.72, 18966.02|276009664, 276017216, 276019712|
|B1|12333.49, 11073.74, 12205.31|242456728, 242467392, 242465544|
|B2|6365.01, 14856.30, 7476.05|242458520, 242475032, 242468784|
|A2|11284.94, 17026.63, 8206.09|276007616, 276009464, 276015600|
|A3|15240.04, 19748.67, 25830.02|276013912, 276022520, 276020072|
|B3|29393.66, 34945.74, 38656.98|242460712, 242463672, 242473984|

中央値は A2 → B2 で 11.28 → 7.48 秒、A3 → B3 で 19.75 → 34.95 秒。前回の2～3秒は再現せず、短縮は確認できない。全組で約33.55 MB（12.2%）の割当削減を確認し採用。ピークメモリ、ディスク読込、DB、画面表示の測定ではない。

追加測定では、150行×300列の合成 SpreadsheetML を用い、同じ Release プロセス内で A と最終版を別の AssemblyLoadContext にロードした。段階コンパイル無効、各版1回予熱、A/B と B/A を交互に各8回。毎回同じ XML を読み、全セルの値・色・行境界の署名が一致。計時は ReadPreview のみ。割当はスレッドの累積値。

| スタイル配置 | 中央値 A → 最終版 | 割当中央値 A → 最終版 |
|---|---:|---:|
| 同じ色が行内で続く | 210.13 → 149.75 ms | 6,685,096 → 5,435,880 B |
| 色がセルごとに交互 | 194.23 → 162.13 ms | 6,685,096 → 5,435,880 B |

追加測定では16〜29%短縮と18.7%の割当削減。大きい入力の安定した短縮や画面表示までの速さは確認できていない。

## 2026-12-21　操作前後のエビデンスとプレビュー

Windows x64 10.0.22000、論理CPU 4、SDK 9.0.313、.NET 9.0.15、Release。基準 A は `78080149d9ff570d6876e9ef516d4f223db19e81`、B は今回の作業差分。[測定値と署名](BENCHMARK-QUALITY.json) と [履歴・不変条件の監査](QUALITY-AUDIT.md) を参照。

**自動比較開始からコピー用XML、サマリー、全行のプレビューデータ完成まで**の中央値は11.37秒から1.96秒へ短縮（5.79倍）。100倍には届かなかった。同じ出力を作るため、従来は単表でもXML化後に全行を読み直して連結し、さらに表示用に再解析していた。新規作成時は1冊のXmlWriterに順次書きながら同じセルを表示用にも保持する。セルの開始・終了タグだけを固定し、値は引き続きWriteStringを通す。保存済みXMLは従来のReadPreviewで読む。

| 測定区間 | A 中央値 ms | B 中央値 ms | A / B | 累積割当バイト A → B |
|---|---:|---:|---:|---:|
| sparse-compare 比較＋JSON | 455.20 | 413.05 | 1.10 | 752,752 → 752,816 |
| wide-compare 比較＋JSON | 155.58 | 153.00 | 1.02 | 22,698,200 → 22,698,264 |
| wide-export 単表XML | 2,155.28 | 1,129.67 | 1.91 | 486,631,824 → 485,097,704 |
| wide-preview 作成済みXMLの読込 | 2,831.97 | 2,917.16 | 0.97 | 276,008,888 → 276,008,888 |
| wide-workflow 自動比較から表示用データまで | 11,367.56 | 1,961.82 | 5.79 | 1,472,679,168 → 555,509,096 |
| wide-save 合成セッションの保存 | 1,166.98 | 1,120.62 | 1.04 | 97,656 → 97,656 |

| 連続した実行順 | wide-workflow A ms | B ms | A / B |
|---|---:|---:|---:|
| B2 → A2 | 10,801.73 | 1,961.82 | 5.51 |
| A3 → B3 | 11,367.56 | 1,774.83 | 6.40 |
| B4 → A4 | 13,084.05 | 2,462.35 | 5.31 |

- 各プロセスの各区間を1回ウォームアップ後、毎回GCを行って3回測定。表はその中央値をさらに3組で集計した中央値とその比。割当量はGC.GetTotalAllocatedBytesの差で、ピーク常駐量は未測定。wide-workflowで累積割当量が62.28%減った。出力文字列・全プレビュー・取得済みデータは引き続きRAMに保持する。
- 最初に無変更のAで既存MSTestを実施。単表出力2,252 ms、読込3,596 ms、比較＋JSON 151 ms。拡張後の予備測定A1/B1は13,488 / 1,696 ms。A1の途中にビルドが重なったため予備扱いとし、以降は両方ビルド済みの状態で順次測定。JSONには予備データも収録した。比較・保存は組ごとの優劣が一定せず、既存XMLの読込は中央値で約3%遅かった。これらの改善は主張しない。
- sparse は30万行×16列、1,000行ごとに更新。wide は1,000行×300列、全行のID以外を更新。DB間は同じ合成辞書を共有し、前後の配列は別。単独区間は従来の主キー比較、wide-workflow はAutoMatch、IDは整数、他は文字列の定義を使用。前後・両DB合計4,000データ行。旧経路はCompare、Render、サマリー、CombineSpreadsheetXml、ReadPreviewを順次実行。新経路はEvidenceWorkbook.AddとFinish。行を生成する費用も含む。個別区間の合計ではない。
- **対象外**は合成入力の生成、実DB接続・メタデータ・COUNT・転送・取得・正規化、UIのタスク切替・グリッド描画、クリップボード・Excel貼付・xlsx保存。wide-workflow にセッション保存・復元は含まない。wide-save は別に保存だけを測定し、結果サマリーは空。実際の画面では保存とプレビューが重なる場合があり、アプリ全体の所要時間や実DB性能を示さない。複数表は回帰テストで検証し、速度は単表で測った。
- 計時外に毎回、比較JSON、XML、全プレビューのJSON（空行、順序、文字、色、最大列数）、サマリーを区間ごとに照合した。デモ4ケースはHTML・テキスト・XMLを照合。保存の署名はファイル長のみで復元の正しさはSessionStoreTestsで検査。従来の抜粋署名に代えて全プレビューを検査し、区間も追加したため、基準レポートは必ず同じ拡張版テストで採取する。

### 再測定（Windows PowerShell 7、.NET 9）

新しい作業用ディレクトリへ元コミットを展開し、計測用のテストファイルだけを共通化する。DB・Excel関連の環境変数は不要。下記は本測定3組を再現する例。今回の実測では予備のA1を全実行の照合先とした。

```powershell
$out = Join-Path $PWD ('artifacts/paired-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $out,"$out/tmp" -Force | Out-Null
$env:TEMP = $env:TMP = "$out/tmp"
git archive 7808014 --output="$out/base.zip"
Expand-Archive "$out/base.zip" "$out/base"
Copy-Item Tests/LargeTableTests.cs "$out/base/Tests/"
$a = "$out/base/Tests/Tests.csproj"
$b = "$PWD/Tests/Tests.csproj"
dotnet build $a -c Release -p:DefineConstants=DBCL_BASELINE
if ($LASTEXITCODE) { throw 'baseline build' }
dotnet build $b -c Release
if ($LASTEXITCODE) { throw 'candidate build' }
$env:EVIDENCE_TUNING_BASELINE = $null
foreach ($id in 'b2','a2','a3','b3','b4','a4') {
    $project = if ($id.StartsWith('a')) { $a } else { $b }
    $env:EVIDENCE_TUNING_REPORT = "$out/$id.json"
    dotnet test $project -c Release --no-build --filter FullyQualifiedName~MeasureCurrentComparisonAndWideExport
    if ($LASTEXITCODE) { throw $id }
    $env:EVIDENCE_TUNING_BASELINE = "$out/b2.json"
}
$env:EVIDENCE_TUNING_BASELINE = $env:EVIDENCE_TUNING_REPORT = $null
```

## 2026-10-08 パフォーマンス改善

変更前は c0ae7eb の比較・出力処理。変更後は本書と同じ作業差分です。
判定条件・変更行の選別・並び順・色・文字列型・NULL/空文字/行なし表示は変更しません。

## 測定結果

Windows / .NET 9 / Release。各ケースを1回ウォームアップ後、3回実測した中央値です。

| 処理 | 条件 | 改善前 | 改善後 | 処理中の割り当て量（前→後） |
|---|---|---:|---:|---:|
| 比較＋結果JSON化 | 各DB 30万行・16列・300行更新 | 191.31 ms | 175.93 ms | 0.66 → 0.66 MiB |
| 比較＋結果JSON化 | 各DB 1000行・300列・1000行更新 | 234.76 ms | 157.95 ms | 21.45 → 21.45 MiB |
| Excel用XML生成 | 上記300列の結果、両DB計2000行 | 972.58 ms | 747.62 ms | 393.65 → 232.12 MiB |

割り当て量はGC.GetTotalAllocatedBytesで測定した合計で、ピークメモリ使用量ではありません。
比較時間には検証用JSON化を含みます。DB取得・COUNT・通信・セッション保存・Excelアプリへの貼り付けは含みません。
実行時のPC負荷による時間のばらつきがあり、全件取得が同じ比率で速くなることを示すものではありません。

## 改善内容

- 列順が同じかの判定を、変更行ごとの繰り返しから比較1回につき各スナップショット1回へ移動。
- 変更セルの色付けを、セルごとの変更列配列探索から、再利用する列別の印の参照へ変更。
- 固定のスタイルIDをセルごとに文字列生成しないよう変更。
- XML宣言を完成文字列へ連結せず最初から同じバッファへ書き、完成XML全体の一時コピーを削減。複数テーブルの連結にも適用。

全列比較の別の最適化案は、一部ケースで速度低下が見られたため採用していません。

## 結果を固定する検証

MSTest `MeasureCurrentComparisonAndWideExport` は、比較結果JSONと、出力XMLのSHA-256を記録します。
既存デモ4ケースについてはHTML・テキスト・XMLすべてを照合します。
今回の変更前後で全7項目が完全一致しました。通常のMSTest 31件も成功しています。

```powershell
$env:EVIDENCE_TUNING_REPORT = "$PWD/artifacts/tuning-current.json"
# 変更前の実行時にはBASELINEを指定せず、同じテストでbefore.jsonを保存する。
$env:EVIDENCE_TUNING_BASELINE = "$PWD/artifacts/tuning-before-20261008.json"
dotnet test Tests/Tests.csproj -c Release --filter FullyQualifiedName~MeasureCurrentComparisonAndWideExport
```

測定生データはローカルの `artifacts/tuning-before-20261008.json` と `artifacts/tuning-after-20261008.json` です。

## Windows画面での確認

更新したexeで既存の設定・追跡対象の復元を確認しました。
テーブル絞り込み欄を削除し、一覧内の文字入力・部分一致候補への上下移動・Esc取消・Enter確定・未知の入力の拒否・マウス選択を確認しています。
選択後の検索列がDB定義（ordersのid/status）に対応することも確認しました。
Windows x64自己完結版のビルド成功、配置したexeとビルド成果物のSHA-256一致を確認済みです。


## 2026-10-10：操作前・操作後の別表とプレビュー

前後の表を追加した後、300列・各DB1,000変更行（前後合計4,000データ行）のXML出力・プレビュー・暗号化保存を測定しました。初回を除外した3回の中央値です。DB取得とExcel貼り付け時間は含みません。

| 処理 | 最終版の時間 | 総割当量 |
|---|---:|---:|
| XML出力 | 3.52秒 | 486.6MB |
| プレビュー | 7.03秒 | 276.0MB |
| セッション保存 | 1.49秒 | 0.10MB |

セルごとの `ReadSubtree` を単一Readerでの走査に変更し、プレビューの総割当量を1,042.6MBから276.0MBへ削減しました。時間は12.36秒から7.03秒でしたが、他アプリの動作による負荷差もあり、一定の速度向上率を保証する値ではありません。総割当量は処理中の割当累計であり、最大常駐メモリではありません。完成XMLとプレビューのセル値は引き続きメモリに保持します。

比較結果、前後別表のXML、デモ4ケースのHTML・テキスト・XMLは、プレビュー最適化前後のSHA-256照合に成功しました。操作後のみの旧形式からは意図的に出力が変わるため、旧形式の出力ハッシュとは比較しません。既存の保存済みXMLは変換せず復元します。

測定データはローカルの `artifacts/before-after-performance.json` と `artifacts/before-after-performance-optimized.json` です。MSTestの `MeasureCurrentComparisonAndWideExport` で再測定できます。デスクトップExcelに複数テーブルの前後表を貼り付けてxlsx保存し、全セルの値・文字列書式・色・数式なしをMSTestで確認しました。実DB統合テストと1億件比較は今回再実行していません。
