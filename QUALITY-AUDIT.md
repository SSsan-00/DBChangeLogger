# 比較とエビデンスの回帰監査

PR #7 後の再検証は [取得・再取得・幅広い差分の測定と反例](BENCHMARK-AFTER-3M.md) を参照。

## 2026-12-22　主キーなしの差分（基準 8f358bb、呼出側指定 GPT-6.3 Astra High）

**割当**　同じ列順なら前の辞書を直接2回列挙し、各走査で行ごとに中断を確認する。並べ替え時だけ中断を確認しながら整列済み配列を作る。片側の残りが空なら識別列を探さない。Windows Release、段階コンパイル無効。A は基準、B は変更後。各2回暖機後 AB・BA 交互に8組を別プロセスで2回。全出力の JSON が順序込みで毎回一致し、割当は版・条件ごとに一定。[全16組・再実行コマンド](BENCHMARK-KEYLESS.md)

| 条件 | 前の行数 / DB | 結果件数 | 割当バイト（A → B） | 削減 | 中央値 ms（A → B） | B が短い組 |
|---|---:|---:|---:|---:|---:|---:|
| copies | 20,000 | 60 | 1,890,224 → 1,241,928 | 34.30% | 71.33 → 76.58 | 7/16 |
| sparse | 20,000 | 40 | 1,933,720 → 1,293,336 | 33.12% | 65.27 → 65.16 | 8/16 |
| reordered | 3,000 | 3,000 | 6,267,728 → 6,219,504 | 0.77% | 48.38 → 47.73 | 11/16 |
| insert | 0 → 3,000 | 3,000 | 3,057,152 → 2,277,152 | 25.51% | 18.91 → 12.30 | 12/16 |

疎な変更で旧案（遅延 Select）は8組中7組で基準より遅かった。直接列挙では基準より短い組が初回5/8、次回3/8。重複主体では両回とも中央値が基準より長い。ばらつきがあり、速度改善や遅延解消は断定しない。採用理由は割当削減と同じ列順での余分な処理の除去。

**整理**　残数を1件使う処理を Take に集約。同点フラグと残行配列2個を廃止し、確定した組だけを局所リストから取り除く。公開APIは不変。本体は Engine.cs のみ（CRLF、テスト・文書別）。基準39,004 B・444行から39,302 B・458行（+298 B、+29/−15行）。半減・100倍速は未達。

**条件と反例**　比較中に辞書・配列・列対応が不変で、列名が一意、行幅が正しいとする。再列挙は同じ順になり、各対象値の前 b 件、後 a 件で後の先頭 min(a,b) 件を相殺し、前の先頭 max(b−a,0) 件を残す。片側が空なら一意値の対応は0件。最高点の異なる対応が並べば列番号だけを無効にし、より高得点の候補だけが再確定できる。RemoveAll は残行の相対順を保つ。例えば値 X の前2件（無視列が順に赤・青）、後1件で、前の末尾から残すと赤でなく青が表示される。件数一致だけでは不十分。

**検査**　01dcbd7・00f5332 の回帰。推定を止めた256シードで、辞書を使わず末尾の一致を1件ずつ消す参照と両DBの Change 全項目をキー順で比較。NULL、空文字、区切り文字、列順、非対称件数を含む。推定の競合・再確定と中断は別例。新規2件は基準でも成功。隔離コピーで残数の取り出しを逆順にすると seed 1 SQL で before:row:2 が before:row:3 になり失敗。有限検査であり履歴復元の保証はない。

通常69件（キーなしの再検査7件を含む）と10万行参照（3,000件）が成功。App Release ビルド警告・エラー0。直接列挙への変更前に、別の非表示デスクトップで DLL の EntryPoint に `--demo` と `--demo-multi` を指定。初期表示・RefreshResults(null) 後とも単表連結XML、再読込プレビュー、グリッド全値・背景色（11×5、23×5）、結果件数（1、2）が一致。デモ自体はキー付き。実DB、通常起動、設定CLI、クリップボード、Excel、配布は対象外。

## 2026-12-22　自動比較のソート候補（基準 6c1dac2、GPT-6.3 Astra High）

変更は本体では `Engine.SortKeys` のみ。列ごとの頻度辞書を比較1回につき2個にし、非NULL件数の再集計と、最初のキーが決まるまでの単列 HashSet 走査を省いた。Engine.cs は +14/−8 行、CRLF 38,669 → 39,004 B。コード半減も100倍速も未達。

Windows x64、論理CPU 4、SDK 9.0.313、.NET 9.0.15、Release、段階コンパイル無効。A は基準、B は変更後。各2回のウォームアップ後、AB・BAを交互に8組。別プロセスで手順を再実行し計16組。`Engine.Compare` 全体を測り、毎回計時外で全結果の JSON 署名が一致。[全サンプル・署名・再実行手順](BENCHMARK-RANKING.md)。

| PG行 / SQL行 × 列 | 中央値 ms A → B | B が短い組 | 累積割当（バイト）A → B | 削減率 |
|---|---:|---:|---:|---:|
| 多種類 12,000 / 12,000 × 24 | 414.48 → 372.83 | 10/16 | 20,580,576 → 12,419,504 | 39.65% |
| 重複・NULL 12,000 / 9,000 × 24 | 333.90 → 394.36 | 9/16 | 12,651,528 → 12,624,136 | 0.22% |
| 定数列多数 1,000 / 1,000 × 300 | 317.45 → 195.69 | 14/16 | 1,741,832 → 1,300,848 | 25.32% |

CPU負荷は隔離しておらず、幅300列のBは85～868 ms。多種類の再測定は376.33 → 376.02 ms、重複主体では2回とも中央値が悪化した。採用根拠は各条件で毎回同じ割当削減量。辞書は最大容量を後続列でも保持し、クリアの費用がある。ピークメモリや実DBの時間は未測定。同じ手順で独立に再測定した3回目の中央値は、多種類 403.91 → 371.44 ms、重複主体 307.50 → 292.01 ms、300列 322.22 → 174.11 ms。重複主体の短縮は安定していない。全回、割当値と署名は変わらなかった。

**等価性**　比較中に入力は不変、行幅は正しく、合計行数が int に収まるとする。列を逐次処理し、次の Clear より前に順位を構成する数値を確定する。各非NULL値で1回加算する総数は頻度和に等しい。操作後（削除なら前）の単列を Ordinal で分けると、DBごとに非NULLの種類数と、NULLがあればその1群になる。したがって空のキーからの増分判定は従来と一致し、以後の複合判定も同じキー列から始まる。順位の種類数にはNULLを足さない。例えば PG=[NULL,""]、SQL=[] で順位用の種類数1を群数に流用すると、空キーの1群を分けられないと誤判定する。

**生成回帰**　`AutomaticSortMatchesMultisetRankingAndPairSeparation` は702afcf・812dfb4の契約を256シードで検査。重なりを1個ずつ相殺し、不変率は分母が全候補で共通なので不変件数で比較。未分離の行対を分ける列を最大3つ採る。先頭列 id が各DB内で一意な文字列のときの選択列・行順、無視列だけの更新、片側0件、件数差を検査。基準・変更後で成功。隔離コピーで単列のNULL群を落とすと seed 9、3列上限を外すと11、重複を集合の共通要素数に替えると16で失敗。全履歴や完全同点の順序を保証する検査ではない。

**確認範囲**　下記「再実行と範囲」の先頭4コマンド相当で67件成功、失敗0、任意計測2件スキップ（10万行参照・100万行比較を実行）。App ビルドは警告・エラー0。非表示の別デスクトップでビルド済み DLL の EntryPoint に `--demo` と `--demo-multi` を個別指定。初期表示と RefreshResults(null) 後の XML 全文、結果1/2件、仮想グリッド11×5 / 23×5の全値と背景色が単表出力の連結・再読込と一致。デモ自体は複数行の自動順位付けを通らない。通常起動・画面外観・DB・設定CLI・クリップボード・Excel・配布は未検証。

## 2026-12-22　ea5a41d からの3段階（呼出側指定 gpt-6.3-astra high）

1. 保存XML読込の変更と6回のプロセス別測定は [BENCHMARK-TUNING.md](BENCHMARK-TUNING.md) の先頭参照。採用理由は累積割当の削減。
2. 自動照合の候補は既に判定除外列を除いた judged から選ぶ。列順を保ち、ソートと業務キーの行選択（操作後、なければ操作前）を MatchRow に集約。変更検出と削除の判定は変更なし。固定署名・参照比較を含む10件成功。Engine.cs（CRLF）は 38,604 → 38,715 → 38,669 B。整理のみで46 B減、行数差0。本体全体では4行・65 B増。
3. SavedPreviewKeepsRowBoundariesAndStyleAtEachCell は接頭辞2種×幅1・5・300。結合文字、絵文字、空白、改行、別名前空間、連続空行と空セルを検査。各セルは読取時の色を保持する。同じIDを再定義したら次のセルから新色になる。元Coreと最終版は成功。隔離コピーで Style 分岐の lastStyle=null だけを削除すると幅1、既定名前空間で最終行先頭が期待 #abcdef に対し #112233 となり失敗。

一時ディレクトリはクローン内。パッケージソースを clear した offline.config と既存キャッシュで Tests、App、各一時プロジェクトを `dotnet restore <project> --configfile artifacts/offline.config -p:NuGetAudit=false`。実行例（artifacts 以下はローカル限定）。

```powershell
$env:TEMP=$env:TMP="$PWD/artifacts/tmp"
dotnet test Tests/Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName~GeneratedEvidenceTests|FullyQualifiedName~OptimizedComparisonMatchesOriginal|FullyQualifiedName~EqualRowCounts'
dotnet test Tests/Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName!~ConfigureTests&FullyQualifiedName!~RealDatabases&FullyQualifiedName!~CapturePerformanceTests&FullyQualifiedName!~ExcelArtifactTests'
dotnet test artifacts/mut/Tests -c Release --no-restore --filter FullyQualifiedName~SavedPreviewKeepsRowBoundariesAndStyleAtEachCell
dotnet vstest artifacts/basecheck/Tests.dll --TestCaseFilter:FullyQualifiedName~SavedPreviewKeepsRowBoundariesAndStyleAtEachCell
dotnet build artifacts/smoke -c Release --no-restore
foreach($flag in '--demo','--demo-multi'){dotnet artifacts/smoke/bin/Release/net9.0-windows/smoke.dll $flag}
```

通常64件成功、失敗0、任意計測4件スキップ（22秒）。旧・現行XMLの一時保存と復元、DTD拒否を含む。App の Release ビルド成功。非表示の専用デスクトップ上でSTAから DBChangeLogger.dll の EntryPoint を呼び、生成直後と RefreshResults(null) 後のXML全文、結果数1／2、仮想グリッド11×5／23×5の全値と書式イベントの背景色を単表出力の連結・再読込と照合。通常起動の自動復元、見た目、DB、設定CLI、クリップボード、Excel、配布は未検証。

対象は初回公開から `7808014` までの23コミット。コミット名だけでは不具合と仕様変更を区別できないので、履歴の差分と現行の期待値を対応付けた。後で変更された仕様を古いまま固定しない。性能と測定範囲は [BENCHMARK-TUNING.md](BENCHMARK-TUNING.md) を参照。

## 2026-12-22　b7756a3 からの追加監査

Windows x64、論理CPU 4、SDK 9.0.313、.NET 9.0.15、Release。基準 A は `b7756a3` の未変更 Core。先行PRの一括出力は両側で有効。実装は Codex CLI 0.177.4 の GPT-6.3 Astra（High）を明示指定。`DBCL_BASELINE` は両側とも未定義。

### 1　キー付き比較

既存の MeasureCurrentComparisonAndWideExport で基準を測定。中央値は30万行の疎な比較＋JSON 472 ms、幅300列の比較＋JSON 159 ms、単表XML 1,195 ms、保存XMLの読込 2,475 ms、新規作成全体 2,300 ms。復元時の汎用XML解析には手を加えず、通常の取得でも繰り返すキー検索を対象とした。

* 操作後の辞書が既定またはOrdinalの場合だけ並行して列挙し、キーが文字列として一致した位置ではその値を使用。最初のずれから通常の辞書検索に戻す。行順の一致を前提にしない。業務キーの不変性検査と変更判定は共通。
* 辞書が不変で同じ比較子を共有すれば、操作前の異なるキーが操作後の同じキーに対応することはない。したがって検索成功数が後の要素数に等しければ全射で、追加検査を省ける。件数だけでは不可。前が a,A で後が a,z なら同数でも z が増える。後だけ大文字小文字を無視すると成功2件でも a を2回数える。この両例を EqualRowCountsDoNotRuleOutInsertions で固定。

[全サンプルと共通の署名](BENCHMARK-KEYED.json) の各区間は [時間msの配列, 累積割当バイトの配列]。full は通常設定の基準と最終版。sparse は `DOTNET_TieredCompilation=0` で同じテストDLLと各版のCoreを使い、A1 B1 B2 A2（比較だけ変更）、A3 B3 B4 A4（最終版）の順に別プロセスで実行。各区間1回ウォームアップ後、GCを挟み3回。全比較JSONを計時外で毎回ハッシュ照合。自動比較では前後のキー文字列を別に生成。各DBで同じ合成入力を共有し、30万行×16列のうち1,000行ごとに更新。逆順と1件の削除＋追加も測定。

| 区間 | A3 → B3 中央値 ms | A4 → B4 中央値 ms | A4 → B4 割当中央値 B |
|---|---:|---:|---:|
| 通常・同順 | 195.30 → 111.81 | 299.16 → 143.88 | 752,816 → 752,216 |
| 自動・同順 | 705.02 → 116.68 | 381.34 → 132.53 | 864,472 → 864,608 |
| 自動・逆順 | 766.07 → 227.80 | 502.04 → 477.92 | 863,896 → 864,608 |
| 自動・入替 | 538.74 → 423.67 | 413.61 → 421.84 | 872,656 → 872,792 |

同順では4組とも短縮。逆順は初回に496 → 750 ms、入替も一部で遅く、割当削減も主張しない。通常設定の単発比較では幅300列の比較が159 → 472 ms、新規作成全体が2,300 → 2,844 msと遅かった。変動が大きく原因は未確定。実DBの順序や全体性能への外挿はできない。

追加検証：幅300列・1,000行を独立したハーネスで再計測。基準と最終版の Core DLL を同じ Release ハーネスに読み込ませ、前後のキー文字列は別インスタンスとした。段階コンパイルを無効にして A1 B1 B2 A2 順、各プロセスで2回ウォームアップ後5回測定。比較＋JSON は 282.42 → 315.90 ms と 287.73 → 283.93 ms、新規作成（比較・XML・集計・プレビュー生成）は 5.16 → 4.76 s と 4.77 → 4.62 s。比較 JSON と XML の署名、集計件数は全回一致。最初の大幅な悪化は再現しなかったが、幅広入力の高速化も断定しない。生データは同 JSON の wideRepeated。別の Windows WinForms スモークでは新規プレビュー・再読込・XMLの文字と色が単体38セル／複数69セルで一致した。

### 2　列順の補正を共通化

主キーあり・なしで別々に実装していた行の並べ替えを Align に統合。検証済みの列対応が恒等なら null で表し、元の配列を共有する。それ以外は出力位置 i に入力の map[i] を置く。業務・通常・自動比較に繰り返していたPG／SQLの引数列も Pg と Sql に集約。キーありでの未適用（null）とキーなしの変更0件（空配列）を区別する。公開シグネチャ、保存形式、出力処理は変更なし。

第1段階直後から Engine.cs は26行追加、23行削除、作業ファイル39,276 → 38,604バイト。全体で本体は基準比16行増。整理後も基準と同じ61件成功。30回の参照比較、40シード100表の固定署名と連結XML全文、全プレビュー、キーなし・混在・業務キーの既存例を含む。full の全署名も一致。保存区間の署名だけはファイル長で、旧形式を含む復元は SessionStoreTests で別に確認。

### 3　複数行の判定と表示の反例

1f8308c、fca9ef5、ee644e2、7808014 の単発例を MultiRowUpdatesKeepBothBlocksAndJudgeRawValuesAcrossAllRows で拡張。通常／自動、両DB各0～4行、差なしまたは共通の任意の1行だけ差ありの計110例。入力件数から独立に前後段の位置、DB順、片側0件の代表行、両側0件、更新色、各サマリーと集約判定を求め、生成時とXML再読込後の両方を検査。件数差なら除外列も×。同数ならどの行でも値差があれば該当列は×。NULLと文字列「〈NULL〉」など4組は見た目が同じでも一致しない。

隔離コピーで EvidenceWorkbook の `evidence.SelectMany(e=>e.Different)` を `evidence.TakeLast(1).SelectMany(e=>e.Different)` に変更。通常、両側2行、先頭だけ差ありで期待×に対し◯となり失敗。元ソースのコピー後は増分ビルドに変異版が残ったため、ファイル一致を確認し `--no-incremental` で再ビルドして成功。有限検査であり全入力の証明ではない。

### 再実行と範囲

下記は EVIDENCE_* 未設定の環境で、既存パッケージの復元後に実行。比較計測は基準側にも同じ Tests/LargeTableTests.cs を使い、各版を事前ビルド。基準レポート取得後に候補側で `EVIDENCE_TUNING_BASELINE` にその絶対パスを設定し、出力先を変更する。full は最後の2つの設定（段階コンパイルと疎な比較限定）を省いて別に採取。

```powershell
$env:EVIDENCE_RUN_PERFORMANCE='1'
$env:EVIDENCE_PERFORMANCE_ROWS='100000'
$env:EVIDENCE_BUSINESS_REPORT="$PWD/artifacts/million.json"
dotnet test Tests/Tests.csproj -c Release --no-restore --filter "FullyQualifiedName!~ConfigureTests&FullyQualifiedName!~RealDatabases&FullyQualifiedName!~CapturePerformanceTests&FullyQualifiedName!~ExcelArtifactTests"
$env:EVIDENCE_TUNING_REPORT="$PWD/artifacts/sparse.json"
$env:DOTNET_TieredCompilation='0'
$env:EVIDENCE_TUNING_SPARSE_ONLY='1'
dotnet test Tests/Tests.csproj -c Release --no-build --filter FullyQualifiedName~MeasureCurrentComparisonAndWideExport
```

最終65件成功、失敗0、スキップ2（計測と1億行）。10万行の参照比較と100万行の業務・自動・キーなしを含む。計測は別途成功。App の Release ビルドは警告・エラー0。ローカルの一時STAテストからビルド済み DBChangeLogger.dll の実際のエントリーポイントを `--demo` と `--demo-multi` で個別に呼び、表示後にXML全文、結果数1／2、仮想グリッド11×5／23×5の全値を照合した。期待値は単表描画と既存の連結・再読込から作成。両フラグでexeも非表示で直接起動し、入力待ちと単一起動用Mutexを確認してテストプロセスを終了した。非表示のままタイトルは取得できなかった。追加2テストは基準のCoreでも成功。通常起動時の自動復元、画面の見た目・DPI、接続設定CLI、DB統合・取得、クリップボード、Excel、配布物は未検証。

## 2026-12-21 の実行記録

Windows x64 / .NET 9 Releaseでアプリをビルド。MSTest全73件のうち66件成功、失敗0件、明示実行用7件スキップ。100,000行の旧参照実装との照合と100万行の業務・自動・キーなし比較を有効にした。参照実装は `7808014` とは異なるため、その速度比は今回の改善値に含めない。別実行した MeasureCurrentComparisonAndWideExport も成功し、重複を除いて67件成功。

未実行の6件は実DBの取得性能1件、実DB統合3件、Excelのxlsx検査1件、1億件の分割比較1件。専用DBと検証用xlsxは提供されていない。Windows画面、クリップボード、実配布処理は操作していない。Publish.ps1のソース一覧はプロジェクトとC#ソース23ファイルおよび接続設定の例1ファイルと静的に照合した。

```powershell
$env:EVIDENCE_RUN_PERFORMANCE = '1'
$env:EVIDENCE_PERFORMANCE_ROWS = '100000'
$env:EVIDENCE_BUSINESS_REPORT = "$PWD/artifacts/million.json"
dotnet test Tests/Tests.csproj -c Release
```

## 重複の整理

新規比較から表ごとの完成XMLのリストと再解析2回を除去し、デモと実取得のサマリー変換を共通化した。旧XMLの読込、外部から呼べる単表描画・連結、業務キーと保存データの互換処理は残した。列ごとのソート候補集計から連結配列と重複走査を除き、DB間判定、複合キー順の調整、取得列の補完もそれぞれ1か所に集約した。画面では呼出元のない単一選択モードを削除した。新しい出力処理を分離して展開したため、製品コードの物理行数は差し引きで増えている。

## テストの読み方

追加した [GeneratedEvidenceTests](Tests/GeneratedEvidenceTests.cs) はMSTestで再現できる有限の検査。外部サービスや生成ライブラリは不要。各行の短縮名はテストメソッドの先頭部分を表す。

| 短縮名 | 検査する性質 |
|---|---|
| GeneratedWorkbooks | seed 0～39、計100表。1～4表、列数・列順・行順・変更率・片側変更・通常／業務／自動／キーなしを変える。特殊文字、空白、改行、NULL、空文字、先頭ゼロ、数式風の文字、絵文字を含む。単表出力を既存の連結器で処理したXMLと新経路の全文、サマリーの順序、再読込した全行の長さ・セル・色を照合。両経路で共有する描画規則の誤りはこれだけでは検出できない。 |
| OperationMatrix | PG操作4種 × SQL操作4種 × 値差の有無 × 自動／旧方式の64例。入力から独立に行位置、空欄、前後の欠落表示、各色、判定を計算。更新前の値が違う場合と、削除の判定がモードで変わる場合を含む。 |
| AutomaticOrder | 1～24件の挿入順を別々に並べ替えた更新。行番号の数値順、単行のソート省略、ID・時刻の差を検査。 |
| KeylessMultisets | 2～13件の循環置換で矛盾する識別候補を同点にする。さらに重複数12 × 14通りでNULL・空文字を含む行の差を検査。 |
| PreviewSignature | 値、色、行順、空行をそれぞれ1か所変えた負の対照。以前の抜粋検査では区別できない変更を全体署名が検出することを確認。 |
| WorkbookRejects、WorkbookCounts | 追加時・確定時の中断、不正なXML文字、前表と区切りを含めて1,048,576行ちょうどと1行超過を検査。 |

GeneratedWorkbooks では共通処理の誤りを見逃さないため、元の `7808014` のCoreでも同じ生成ループを実行し、結果を固定した。表ごとに比較結果のJSON、HTML、テキスト、単表XMLの順でCRLFをLFにそろえ、各末尾にNULを加えたUTF-8列を順に連結したSHA-256が `B50B2DB1B9CF65A327970DD248F0D3C64E9E0CAFCD30AF80DA877B2C5970D92C`。新旧経路の連結XML同士は改行変換なしの全文で比較する。

## 変更履歴の台帳

「例」は既存の具体例。「未」は自動化されていない部分。テストが存在してもDBやExcelが必要なものは今回の実行済みに含めない。

| 変更 | 現在の契約・対応する検査 | 残る範囲 |
|---|---|---|
| af97065 | 初回公開。既存の OptimizedComparisonMatchesOriginal が30回の列順・NULL・無視列・混在操作を旧方式の参照実装と比較 | 初回公開より前は履歴なし。参照実装は自動比較用ではない |
| 2fdf042 | 列判定の位置を OperationMatrix で固定 | 後続の集約形式を検査 |
| 28d1819 | ◯と×の文字・背景色を OperationMatrix で検査 | Excel実画面は未 |
| 4a9869e | 例 FailedConnections が両方の失敗と既存設定の保持を確認 | 成功・片側成功の実接続は未 |
| 1f8308c | 集約行は OperationMatrix、複数行の単一列差は例 OneMismatchingValue、メタデータは TableCatalogTests | 選択画面は未 |
| c6ae684 | 余分な件数セルがないことは例 Render_OmitsSummaryCells、行数は OperationMatrix | なし（出力範囲） |
| 82a4c8f | 片側だけの変更の判定は OperationMatrix。表示は後続2件が優先 | 各キーごとに相手行を表示する旧仕様は廃止 |
| fca9ef5 | DB順と変更なしの空欄を OperationMatrix で検査 | 両側複数行は例 Render_ChangedKeys |
| ee644e2 | 相手の変更0件なら代表1行、両方0件ならデータ0行を OperationMatrix で検査 | 片側複数行は例 Render_OneSidedChanges |
| eaefdd4 | GeneratedWorkbooks と例 SessionRoundTrip、OldAndTwoTableEvidence。複数設定と旧XML保持 | 再起動・接続先切替の画面操作は未 |
| 52923c8 | ソースの空行の末尾空白だけを削除 | 実行時の変更なし |
| 408c551 | 操作後の値が同じ更新は OperationMatrix | コンボボックスの部分一致・確定・取消は未 |
| 1bb0ba5 | 追跡一覧の高さ | 未。DPI、横スクロール、8件境界の画面検査が必要 |
| c0ae7eb | 削除後・追加前の全列の行なし表示と色を OperationMatrix で検査 | なし（出力範囲） |
| 674cc2b | 業務キーは GeneratedWorkbooks、例 BusinessKeysReject、DeletionAndReplacement、ColumnDefinitions、TypedReaders | 実DB、型変換の全組合せは未 |
| b38f3eb | 採番・日時を照合候補から外しても判定することを AutomaticOrder で検査 | 実DBのrowversionは未 |
| 01dcbd7 | キーなし重複の相殺は KeylessMultisets、混在は例 KeylessTablesInferUpdates | 旧設定からの画面移行は未 |
| 00f5332 | 曖昧な更新の前値を捏造しないことを KeylessMultisets で検査 | 実際の更新履歴は復元不能 |
| 702afcf | 位置比較は AutomaticOrder、複合ソートは例 AutomaticSortSelects | 型が混在する比較順は下記の制約あり |
| 812dfb4 | 単行省略は AutomaticOrder。上限3列は例 AutomaticSortingSkipsSingleRows（400列） | 最小キーの保証なし |
| 457a1b3 | 配布物を明示リストで限定 | 配布ZIP作成・起動は未 |
| 782aa1e | GeneratedWorkbooks、PreviewSignature、例 PreviewReadsExact、PreviewPreservesEmptyRows | グリッド描画、Excel貼付・xlsx再検査は未 |
| 7808014 | 前後表は OperationMatrix、GeneratedWorkbooks、例 BeforeOnlyOversizeCells、CombinedTablesCount。ソース一覧に追加ファイルを明示 | 公開用アーカイブ作成は未 |

## 成り立つ条件と反例

以下はコードに沿った論証と反例。生成テストの成功を形式証明とは扱わない。

### 変更検出と判定

* **前提**　取得済みの辞書と配列は不変、各行は列数と同じ長さ、列名は大文字小文字を無視して一意、キー付き行は同一DB内の同じキーで追跡できるものとする。列集合の一致と一意性から列番号の対応は全単射。同じ列順で同一配列なら全対象列が等しいため早期終了できる。反例として、前後で共有した配列を後から書き換えると前値を失う。Snapshotは配列の不変性を型で強制していない。
* **キー付き候補の完全性**　前辞書の走査で消滅と共通キーの対象列差をすべて拾い、後辞書の走査で新規キーをすべて拾う。この3集合は互いに素で、各DBのそれ以外のキーは変更なし。並列時も読取専用の入力から別々の集合へ書き、両走査が終わってから旧方式では和集合、自動方式では各DBの候補を使う。
* **操作と最終値**　操作種別が違えば全判定列が異なる。同種の更新・追加なら両方式とも後値を比較する。両方削除なら旧方式は後値が共にnull、自動方式は前値を比較する。従って異なる値を削除したときに全モードで一致するとは限らない。件数が違うと全結果を不一致にし、表示は除外列を含めて全列×にする。件数が同じ場合、除外を優先した上で列ごとの不一致集合の和を表示する。

### キーなしの限界と順序

* 対象列の値ベクトルごとに前の個数を b、後を a とする。後の各行は正の残数を1だけ減らすか追加候補になる。帰納的に残数は max(b−a, 0)、追加候補数は max(a−b, 0)。NULLと空文字は異なる。残った行のうち同一の非NULL値が前後各1回だけ現れる列による対応は単射。同点で対応が食い違う場合は前値を割り当てない。残りの前後件数を r, s とすると更新表示は min(r,s) 件、追加と削除はそれぞれ s, r からその数を引いた件数。
* 前が A、後が B の1列1行だけなら、更新と削除後の再追加の観測結果は同一。履歴の一意な特定は不可能。無視列だけ異なる重複行では前のどのコピーが残ったかも不明。入力順の任意の変更で無視列を含む表示まで不変という保証はない。
* SortKeys の旧集計は各列についてPGとSQLの頻度を数え、両者を連結して前後値のある件数と不変件数を足していた。後二者は各行の指示関数の和なので、頻度走査に併合しても同じ整数になる。空のキーへの射影は非空のDBごとにちょうど1種類。候補順位、異なる組数が増える条件、3列の上限は同じ。自動ソートは一意キーを保証しない。例えば全16通りの4ビット行は3ビットでは最大8種類にしか分けられない。
* 型付き比較は正規化された同型の入力を想定する。数値列に不正な文字列が混じれば、数値比較で `2 < 10`、文字列比較で `10 < 1a < 2` となり推移律が崩れる。互換性のため既存の比較方法を維持した。全値で同点なら Array.Sort の安定性も仮定できない。

### 出力の一致と上限

* 変更件数を p, s とし、証跡が空なら D=0、それ以外は D=max(1,p)+max(1,s)。DBごとに変更行だけを元の順に列挙し、0件なら代表1行を出すため、各段は正確に D データ行となる。前後で同じ列挙に対して参照する値だけを替える。説明行数を L とすると、合計 L+6+2D 行（段名2、列名2、空行1、判定1）。2表目以降はさらに1行。各表の開始前に累積値をlongで検査し、列数はDB・操作を含め、文字数は表示変換後に検査する。
* 新規作成時の各行は同じセル列から1回だけXMLとプレビューへ渡す。スタイルIDと背景色は同じ7色の表から決まり、固定タグ以外は WriteString を通す。読込時の改行正規化に合わせてプレビューではCRLFとCRをLFにする。空行は長さ0、空セルは値が空の1セルとして区別する。行ごとに新しい配列を保持するので、作業配列を次行で再利用しても以前の行は変わらない。保存済みXMLや任意の外部XMLにこの生成規則を仮定せず、元の読込処理を使う。
* 表示は可逆ではない。DBのNULLと文字列 `〈NULL〉`、改行と文字列 `\n` はそれぞれ同じ表示になり得る。判定は表示変換の前に行う必要がある。
