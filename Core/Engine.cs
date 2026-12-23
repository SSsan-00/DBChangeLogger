using System.Data.Common;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using Npgsql;
using Npgsql.PostgresTypes;
using Microsoft.Data.SqlClient;
[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
namespace DbEvidence;
public record TableSpec(string Schema, string Name, string[] Keys, string[] Ignored,TableFilter? Filter=null,string[]? Columns=null,TableFilter[]? Filters=null,string FilterJoin="AND",string[]? FilterJoins=null,TableColumn[]? Definition=null,string[]? MatchKeys=null,string[]? ComparisonIgnored=null,bool BusinessIdentity=false,bool AutoMatch=false,string[]? AutoMatchExcluded=null) {
 public TableFilter[] Conditions=>Filters??(Filter is {} f?[f]:[]);
 public string JoinBefore(int index)=>FilterJoins is {} joins?joins[index-1]:FilterJoin;
 public TableSpec WithAutomaticMetadata(TableSpec other)=>this with{AutoMatchExcluded=Keys.Concat(other.Keys)
  .Concat((Definition??[]).Concat(other.Definition??[]).Where(c=>c.UnstableForMatching).Select(c=>c.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()};
}
// UIに表示してよい、自前の検証理由だけを扱う。ドライバー例外やレコード値は含めない。
public class ComparisonConfigurationException(string message):InvalidOperationException(message);
public record TableFilter(string Column,string Operator,string Value,string Type="文字列",string Upper="");
// 取得後は行配列も辞書も変更しない。同値の行を操作前後で共有し、参照一致で比較を省略するため。
public record Snapshot(string[] Columns, Dictionary<string,string?[]> Rows, DateTimeOffset At,bool Keyless=false);
public record Change(string Key, string Operation, string?[]? Before, string?[]? After, int[] Changed,bool Uncertain=false);
public record Evidence(string Key, Change Pg, Change Sql, bool Match, int[] Different,string[]? SortColumns=null);
public record PreviewCell(string Value,string Color) {
 // 値と色が一致する隣接セルは同じ不変レコードを共有する。行配列は共有しない。
 internal static PreviewCell Create(string value,string color,PreviewCell? previous)=>
  previous!=null&&previous.Color==color&&previous.Value==value?previous:new(value,color);
}
public record EvidencePreview(PreviewCell[][] Rows,int ColumnCount);
// Diagnostic fields are fixed labels and a completed-row count; driver messages are never exposed.
public sealed class CaptureFailureException : InvalidOperationException {
 public string Provider { get; }
 public string Stage { get; }
 public int CompletedRows { get; }
 public string Reason { get; }
 internal CaptureFailureException(bool pg,string stage,int rows,Exception error):base("Database capture failed.") {
  Provider=pg?"PostgreSQL":"SQL Server";Stage=stage;CompletedRows=rows;
  Reason=stage=="接続"?"接続設定または接続エラー":Classify(error);
 }
 static string Classify(Exception e) {
  if(e is PostgresException { SqlState: "57014" }) return "サーバーによる中断（時間制限またはキャンセル）";
  if(e is InvalidOperationException { Message: "主キーがNULLです。" }) return "主キーがNULLです";
  if(e is InvalidOperationException { Message: "主キーが一意ではありません。" }) return "主キーが重複しています";
  if(e is TimeoutException || e is SqlException sql && sql.Number == -2 || e.InnerException is TimeoutException) return "タイムアウト";
  if(e is Npgsql.PostgresException || e is SqlException) return "データベースエラー";
  if(e is System.IO.IOException || e is NpgsqlException) return "通信またはドライバーエラー";
  if(e is InvalidCastException or NotSupportedException or OverflowException or FormatException or ArgumentOutOfRangeException) return "データ型または値の変換エラー";
  if(e is InvalidOperationException) return "取得データまたは設定エラー";
  return "その他のエラー";
 }
}
internal sealed class CaptureState { public string Stage="接続"; public int Rows; }
public static class Engine {
 public const string ExcelLimitError="Excelの上限（1セル32,767文字、1,048,576行、16,384列）を超えるため、エビデンスをコピーできません。対象を絞ってください。";
 static string Q(string s, bool pg) => pg ? "\""+s.Replace("\"","\"\"")+"\"" : "["+s.Replace("]","]]")+"]";
 public static string? Normalize(object v) => v switch { DBNull => null, byte[] b => Convert.ToHexString(b), DateTime d => d.ToString("yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture), DateTimeOffset d => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture), decimal d => d.ToString("G29",CultureInfo.InvariantCulture), IFormattable f => f.ToString(null,CultureInfo.InvariantCulture), _ => v.ToString() };
 public static async Task<Snapshot> Capture(bool pg,string connection,TableSpec spec,Snapshot? previous=null,CancellationToken cancellationToken=default,IProgress<int>? progress=null,long expectedRows=0) {
 var state=new CaptureState();
 try {
 if(spec.Keys.Length==0&&!spec.AutoMatch) throw new InvalidOperationException("主キーを指定してください。");
 await using DbConnection db=pg?new NpgsqlConnection(connection):new SqlConnection(connection);
 await db.OpenAsync(cancellationToken);
 state.Stage="トランザクション開始";
 // Serializable is retained for the entire read.
 await using var tx=await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,cancellationToken);
 state.Stage="クエリ開始";
 await using var cmd=CreateSelectCommand(db,pg,spec);cmd.Transaction=tx;
 (string[] columns,Dictionary<string,string?[]> rows) result;
 if(pg) {
 // A cursor belongs to this connection and transaction. Each FETCH retains the existing command timeout.
 cmd.CommandText="DECLARE dbcl_capture NO SCROLL CURSOR FOR "+cmd.CommandText;
 await cmd.ExecuteNonQueryAsync(cancellationToken);
 await using var fetch=db.CreateCommand();fetch.Transaction=tx;fetch.CommandTimeout=cmd.CommandTimeout;
 fetch.CommandText="FETCH FORWARD 5000 FROM dbcl_capture";
 await using var reader=await fetch.ExecuteReaderAsync(cancellationToken);
 state.Stage="行の読み取り";
 result=await ReadRows(reader,pg,spec,previous,cancellationToken,progress,expectedRows,state,async current=>{
  await current.DisposeAsync();return await fetch.ExecuteReaderAsync(cancellationToken);
 },5000);
 await reader.DisposeAsync();
 fetch.CommandText="CLOSE dbcl_capture";await fetch.ExecuteNonQueryAsync(cancellationToken);
 } else {
 await using var reader=await cmd.ExecuteReaderAsync(cancellationToken);
 state.Stage="行の読み取り";
 result=await ReadRows(reader,pg,spec,previous,cancellationToken,progress,expectedRows,state);
 }
 state.Stage="確定";
 await tx.CommitAsync(cancellationToken);
 var (columns,rows)=result;
 return new(columns,rows,DateTimeOffset.UtcNow,spec.Keys.Length==0);
 } catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested) { throw; }
 catch(Exception) when(cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
 catch(ComparisonConfigurationException) { throw; }
 catch(FormatException) when(state.Stage=="クエリ開始") { throw; }
 catch(OverflowException) when(state.Stage=="クエリ開始") { throw; }
 catch(Exception e) { throw new CaptureFailureException(pg,state.Stage,state.Rows,e); }
 }
 internal static async Task<(string[] Columns,Dictionary<string,string?[]> Rows)> ReadRows(DbDataReader reader,bool pg,TableSpec spec,
 Snapshot? previous,CancellationToken cancellationToken,IProgress<int>? progress,long expectedRows,CaptureState? state=null,Func<DbDataReader,Task<DbDataReader>>? nextBatch=null,int batchSize=0) {
 var columns=Enumerable.Range(0,reader.FieldCount).Select(reader.GetName).ToArray();
 if(columns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=columns.Length) throw new InvalidOperationException("重複する列名があります。");
 var keys=spec.Keys.Select(k=>Array.FindIndex(columns,c=>string.Equals(c,k,StringComparison.OrdinalIgnoreCase))).ToArray();
 if(keys.Any(k=>k<0)) throw new InvalidOperationException("指定した主キー列がありません。");
 if(spec.Columns is not {Length:>0}&&spec.Ignored.Any(k=>!columns.Contains(k,StringComparer.OrdinalIgnoreCase))) throw new InvalidOperationException("除外列がありません。");
 if(spec.Keys.Intersect(spec.Ignored,StringComparer.OrdinalIgnoreCase).Any()) throw new InvalidOperationException("主キーは除外できません。");
 var matchIndexes=ComparisonIndexes(columns,spec);
 var matchingRows=matchIndexes.Length>0&&!matchIndexes.SequenceEqual(keys)?new HashSet<string?[]>((int)Math.Clamp(expectedRows,0,1_000_000),new RowKeyComparer(matchIndexes)):null;
 // ponytail: snapshots stay in RAM; disk partitions are needed beyond available memory.
 // COUNTは取得と別時点なので容量のヒントにだけ使う。巨大な見積りで取得前にメモリを使い切らないよう初期確保は100万件まで。
 var rows=new Dictionary<string,string?[]>(previous?.Rows.Count??(int)Math.Clamp(expectedRows,0,1_000_000),StringComparer.Ordinal);
 // 主キーなしの通番は取得内だけの識別子。DBの返却順を前後の行対応と解釈しない。
 var reuse=spec.Keys.Length>0&&previous!=null&&!previous.Keyless&&columns.SequenceEqual(previous.Columns,StringComparer.OrdinalIgnoreCase);
 var readers=Enumerable.Range(0,columns.Length).Select(i=>ReaderForColumn(reader,i)).ToArray();
 var keyValues=new string?[keys.Length];
 var cursor=reuse?previous!.Rows.GetEnumerator():default;
 string?[]? scratch=null;
 var currentReader=reader;
 try {
 while(true) {
 var batchRows=0;
 while(await currentReader.ReadAsync(cancellationToken)) {
 batchRows++;
 // 実際に100万件を超えてから、通常の倍増を繰り返さずに予約する。過小・過大なCOUNTでも最後まで読む。
 if(rows.Count==1_000_000&&expectedRows is >1_000_000 and <=3_000_000) {
 rows.EnsureCapacity((int)expectedRows);
 matchingRows?.EnsureCapacity((int)expectedRows);
 }
 // 同じ位置の行は書式変換時の候補にすぎない。行の対応は必ず主キーで確認する。
 var candidate=reuse&&cursor.MoveNext()?cursor.Current:default;
 var row=scratch??new string?[columns.Length];scratch=null;
 int column=0;
 try {
 for(;column<row.Length;column++)row[column]=currentReader.IsDBNull(column)?null:readers[column](currentReader,column,candidate.Value?[column]);
 } catch(Exception e) when(e is InvalidCastException or NotSupportedException or OverflowException or FormatException or ArgumentOutOfRangeException) {
 if(state!=null)state.Stage=$"行の読み取り（列 {column+1}）";
 throw;
 }
 if(matchIndexes.Length>0)ValidateMatchingRow(row,matchIndexes,matchingRows,spec,pg?"PostgreSQL":"SQL Server");
 for(var i=0;i<keys.Length;i++){keyValues[i]=row[keys[i]];if(keyValues[i]==null)throw new InvalidOperationException("主キーがNULLです。");}
 // 複合キーを区切り文字で連結すると値に区切り文字がある場合に衝突するため、JSON配列で識別する。
 var key=keys.Length==0?"row:"+rows.Count.ToString(CultureInfo.InvariantCulture):JsonKey(keyValues,candidate.Key);
 string?[]? old=null;
 if(candidate.Key==key){key=candidate.Key;old=candidate.Value;}
 else if(reuse)previous!.Rows.TryGetValue(key,out old);
 if(old!=null) {
 var same=true;for(var i=0;i<row.Length;i++)if(row[i]==old[i])row[i]=old[i];else same=false;
 // 対応列の重複検査用集合に登録した配列は書き換えない。
 if(same){if(matchingRows==null)scratch=row;row=old;}
 }
 if(!rows.TryAdd(key,row)){if(spec.BusinessIdentity)throw ConfigurationError(spec,$"{(pg?"PostgreSQL":"SQL Server")}の操作前後の識別列（{string.Join(", ",spec.Keys)}）が重複しています。別の対応列を選択してください。");throw new InvalidOperationException("主キーが一意ではありません。");}
 if(state!=null)state.Rows=rows.Count;
 if(rows.Count%10000==0)progress?.Report(rows.Count);
 }
 if(nextBatch==null||batchRows<batchSize)break;
 currentReader=await nextBatch(currentReader);
 }
 } finally { if(!ReferenceEquals(currentReader,reader))await currentReader.DisposeAsync(); }
 progress?.Report(rows.Count);return(columns,rows);
 }
 // ASCII数字だけの単一キーはJSONでエスケープ不要。旧キーは括弧・引用符も含めて照合する。
 static string JsonKey(string?[] values,string? previous=null) {
 if(values is not [string id]||id.AsSpan().ContainsAnyExceptInRange('0','9'))
 return System.Text.Json.JsonSerializer.Serialize(values);
 if(previous!=null&&previous.StartsWith("[\"",StringComparison.Ordinal)&&previous.EndsWith("\"]",StringComparison.Ordinal)
    &&previous.Length==id.Length+4&&previous.AsSpan(2,id.Length).SequenceEqual(id))return previous;
 return "[\""+id+"\"]";
 }
 // 行配列をコピーせず、指定列の値だけで一意性を検証する。検証用集合は取得終了時に解放する。
 sealed class RowKeyComparer(int[] indexes):IEqualityComparer<string?[]> {
 public bool Equals(string?[]? x,string?[]? y){if(ReferenceEquals(x,y))return true;if(x==null||y==null)return false;foreach(var i in indexes)if(x[i]!=y[i])return false;return true;}
 public int GetHashCode(string?[] row){var hash=new HashCode();foreach(var i in indexes)hash.Add(row[i],StringComparer.Ordinal);return hash.ToHashCode();}
 }
 static ComparisonConfigurationException ConfigurationError(TableSpec spec,string reason)=>new($"{spec.Name}: {reason}");
 public static string[] AutomaticMatchingExcluded(TableSpec spec)=>spec.Keys.Concat(spec.AutoMatchExcluded??[])
  .Concat((spec.Definition??[]).Where(c=>c.UnstableForMatching).Select(c=>c.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
 // 主キーの有無にかかわらずPG操作前の列順にそろえる。並べ替え不要なら元の行を共有する。
 static string?[] Align(string?[] row,int[]? order) {
  if(order==null)return row;
  var aligned=new string?[order.Length];
  for(var i=0;i<order.Length;i++)aligned[i]=row[order[i]];
  return aligned;
 }
 static (Change[]? Changes,string? Identity) KeylessChanges(Snapshot before,Snapshot after,int[]? beforeMap,int[]? afterMap,int[] active,int[] stable,CancellationToken token) {
  if(!before.Keyless&&!after.Keyless)return default;
  // 同じ列順なら不変の辞書を再走査。列順が違うときだけ整列済みの行を保持する。
  IEnumerable<KeyValuePair<string,string?[]>> b=before.Rows;
  if(beforeMap!=null)b=before.Rows.Select(r=>{
   token.ThrowIfCancellationRequested();
   return KeyValuePair.Create(r.Key,Align(r.Value,beforeMap));
  }).ToArray();
  var counts=new Dictionary<string?[],int>(Math.Min(before.Rows.Count,1_000_000),new RowKeyComparer(active));
  foreach(var (_,row) in b){token.ThrowIfCancellationRequested();CollectionsMarshal.GetValueRefOrAddDefault(counts,row,out _)++;}
  bool Take(string?[] row) {
   ref var count=ref CollectionsMarshal.GetValueRefOrNullRef(counts,row);
   if(System.Runtime.CompilerServices.Unsafe.IsNullRef(ref count)||count==0)return false;
   count--;
   return true;
  }
  var added=new List<(string Key,string?[] Row)>();
  foreach(var (key,row) in after.Rows){token.ThrowIfCancellationRequested();var aligned=Align(row,afterMap);if(!Take(aligned))added.Add((key,aligned));}
  var removed=new List<(string Key,string?[] Row)>();
  // 後のうち追加でない行は前をちょうど1件ずつ消費した。残数を取り切れば末尾の再走査は不要。
  var remaining=before.Rows.Count-(after.Rows.Count-added.Count);
  foreach(var item in b){
   token.ThrowIfCancellationRequested();
   if(removed.Count==remaining)break;
   if(Take(item.Value))removed.Add((item.Key,item.Value));
  }
  // 重複行は集合に潰さず件数差を残す。変更なしの行を除いてから識別列候補を調べる。
  Dictionary<string,(string Key,string?[] Row)>? best=null;var bestIndex=-1;
  foreach(var index in stable) {
   if(removed.Count==0||added.Count==0)break;
   Dictionary<string,(string Key,string?[] Row)?> Unique(List<(string Key,string?[] Row)> rows) {
    var values=new Dictionary<string,(string Key,string?[] Row)?>(StringComparer.Ordinal);
    foreach(var row in rows){token.ThrowIfCancellationRequested();if(row.Row[index] is {} value){if(!values.TryAdd(value,row))values[value]=null;}}
    return values;
   }
   var old=Unique(removed);var next=Unique(added);var candidate=new Dictionary<string,(string Key,string?[] Row)>(StringComparer.Ordinal);
   foreach(var (value,row) in old){token.ThrowIfCancellationRequested();if(row is {} source&&next.TryGetValue(value,out var target)&&target is {} destination)candidate.Add(source.Key,destination);}
   if(candidate.Count==0)continue;
   if(best==null||candidate.Count>best.Count){best=candidate;bestIndex=index;}
   else if(candidate.Count==best.Count&&!candidate.All(pair=>best.TryGetValue(pair.Key,out var other)&&other.Key==pair.Value.Key))bestIndex=-1;
  }
  // 最高点は保持し、同点で対応が異なる場合は上回る候補が出るまで識別列を未確定にする。
  var changes=new List<Change>();
  if(best!=null&&bestIndex>=0) {
   var used=new HashSet<string>(StringComparer.Ordinal);
   foreach(var (key,row) in removed)if(best.TryGetValue(key,out var next)){token.ThrowIfCancellationRequested();used.Add(next.Key);changes.Add(new(key,"更新",row,next.Row,active.Where(i=>row[i]!=next.Row[i]).ToArray()));}
   removed.RemoveAll(r=>best.ContainsKey(r.Key));
   added.RemoveAll(r=>used.Contains(r.Key));
  }
  var updates=Math.Min(removed.Count,added.Count);
  // ponytail: 主キーなしでは更新と削除＋再追加を区別できない。件数の重なる分は更新表示とし、履歴が必要ならDB側の変更記録を使う。
  // 不明な更新前の値は割り当てない。更新後の行だけを出力し、全対象セルを黄色にする。DB間判定は別途ソート後の値で行う。
  for(var i=0;i<added.Count;i++){token.ThrowIfCancellationRequested();var (key,row)=added[i];changes.Add(new("after:"+key,i<updates?"更新":"追加",null,row,active,updates>0));}
  foreach(var (key,row) in removed.Skip(updates)){token.ThrowIfCancellationRequested();changes.Add(new("before:"+key,"削除",row,null,active,updates>0));}
  return(changes.ToArray(),bestIndex<0?null:before.Columns[beforeMap?[bestIndex]??bestIndex]);
 }
 static string?[] MatchRow(Change c)=>c.After??c.Before!;
 static int[] SortKeys(Change[] pg,Change[] sql,int[] active,int[] preferred,CancellationToken token) {
  if(pg.Length<=1&&sql.Length<=1)return [];
  var total=pg.Length+sql.Length;
  var p=new Dictionary<string,int>(StringComparer.Ordinal);
  var s=new Dictionary<string,int>(StringComparer.Ordinal);
  var ranked=active.Select(index=>{
   token.ThrowIfCancellationRequested();
   var known=0;var unchanged=0;var nonNull=0;
   int Groups(Change[] changes,Dictionary<string,int> counts) {
    counts.Clear();
    var hasNull=false;
    foreach(var c in changes) {
     token.ThrowIfCancellationRequested();
     if(MatchRow(c)[index] is {} v){CollectionsMarshal.GetValueRefOrAddDefault(counts,v,out _)++;nonNull++;}else hasNull=true;
     if(c.Before!=null&&c.After!=null){known++;if(c.Before[index]==c.After[index])unchanged++;}
    }
    // NULLは順位の種類数に含めないが、単列でのグループ数にはDBごとに1つ加える。
    return counts.Count+(hasNull?1:0);
   }
   var groups=Groups(pg,p)+Groups(sql,s);
   return new{Index=index,Preferred=preferred.Contains(index),Unchanged=known==0?0:(double)unchanged/known,
    Overlap=p.Sum(pair=>Math.Min(pair.Value,s.GetValueOrDefault(pair.Key))),NonNull=nonNull,Distinct=p.Count+s.Count,Groups=groups};
  }).OrderByDescending(c=>c.Preferred).ThenByDescending(c=>c.Unchanged).ThenByDescending(c=>c.Overlap).ThenByDescending(c=>c.NonNull).ThenByDescending(c=>c.Distinct).ThenBy(c=>c.Index).ToArray();
  var keys=new List<int>();
  int Distinct(Change[] changes,int[] indexes){var seen=new HashSet<string?[]>(new RowKeyComparer(indexes));foreach(var c in changes){token.ThrowIfCancellationRequested();seen.Add(MatchRow(c));}return seen.Count;}
  // 空のキーでは、空でないDBごとに1グループ。
  var distinct=Math.Min(pg.Length,1)+Math.Min(sql.Length,1);
  // ponytail: 変更行だけを貪欲に調べる。最小の複合キーの総当たり探索は行わず、同値なら全取得値で順番を固定する。
  foreach(var candidate in ranked){
   var count=candidate.Groups;
   if(keys.Count>0){var next=keys.Append(candidate.Index).ToArray();count=Distinct(pg,next)+Distinct(sql,next);}
   if(count>distinct){keys.Add(candidate.Index);distinct=count;}if(distinct==total||keys.Count==3)break;}
  if(keys.Count==0&&ranked.Length>0)keys.Add(ranked[0].Index);
  return keys.ToArray();
 }
 static int CompareSortValue(string? a,string? b,TableColumn? column) {
  if(a==b)return 0;if(a==null)return -1;if(b==null)return 1;
  if(a.Length==0||b.Length==0)return a.Length==0?-1:1;
  if(column?.Numeric==true){
   if(decimal.TryParse(a,NumberStyles.Float,CultureInfo.InvariantCulture,out var x)&&decimal.TryParse(b,NumberStyles.Float,CultureInfo.InvariantCulture,out var y))return x.CompareTo(y);
   if(double.TryParse(a,NumberStyles.Float,CultureInfo.InvariantCulture,out var dx)&&double.TryParse(b,NumberStyles.Float,CultureInfo.InvariantCulture,out var dy))return dx.CompareTo(dy);
  }
  if(column?.ValueType is "DateTime" or "DateTimeOffset" or "DateOnly"&&DateTimeOffset.TryParse(a,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var da)&&DateTimeOffset.TryParse(b,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var db))return da.CompareTo(db);
  if(column?.ValueType is "TimeSpan" or "TimeOnly"&&TimeSpan.TryParse(a,CultureInfo.InvariantCulture,out var ta)&&TimeSpan.TryParse(b,CultureInfo.InvariantCulture,out var tb))return ta.CompareTo(tb);
  return StringComparer.Ordinal.Compare(a,b);
 }
 static int[] ComparisonIndexes(string[] columns,TableSpec spec) {
 var match=spec.MatchKeys??[];var excluded=spec.ComparisonIgnored??[];
 if(spec.MatchKeys is {Length:0}||match.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=match.Length)
 throw ConfigurationError(spec,"DB間の対応列を選択してください。重複した列は指定できません。");
 if(match.Intersect(spec.Ignored,StringComparer.OrdinalIgnoreCase).Any())throw ConfigurationError(spec,"DB間の対応列は変更検出から除外できません。");
 foreach(var name in match.Concat(excluded))if(!columns.Contains(name,StringComparer.OrdinalIgnoreCase))throw ConfigurationError(spec,"比較設定に取得対象外の列があります。取得列・比較設定を見直してください。");
 return match.Select(k=>Array.FindIndex(columns,c=>string.Equals(c,k,StringComparison.OrdinalIgnoreCase))).ToArray();
 }
 static void ValidateMatchingRow(string?[] row,int[] indexes,HashSet<string?[]>? seen,TableSpec spec,string database) {
 foreach(var i in indexes)if(row[i]==null)throw ConfigurationError(spec,$"{database}のDB間の対応列（{string.Join(", ",spec.MatchKeys!)}）にNULLがあります。別の対応列を選択してください。");
 if(seen!=null&&!seen.Add(row))throw ConfigurationError(spec,$"{database}のDB間の対応列（{string.Join(", ",spec.MatchKeys!)}）が重複しています。複数列の組み合わせなどを選択してください。");
 }
 // 型は列ごとに一度だけ判定。主要な値型はobjectへのボックス化を避け、Normalizeと同じ書式を使う。
 internal delegate string? ReadValue(DbDataReader reader,int index,string? previous=null);
 static ReadValue ReaderForColumn(DbDataReader reader,int i) {
 if(reader is NpgsqlDataReader pg) {
   PostgresType type=pg.GetPostgresType(i);
   while(type is PostgresDomainType domain)type=domain.BaseType;
   // Built-in PostgreSQL OIDs: date, timestamp, timestamptz.
   if(type.OID is 1082 or 1114 or 1184)return PostgresTemporalReader(type.OID==1082);
 }
 return ValueReader(reader.GetFieldType(i));
 }
 static ReadValue PostgresTemporalReader(bool date) {
 long last=default;string? text=null;
 return (reader,index,previous)=>{
 long raw=date?reader.GetFieldValue<int>(index):reader.GetFieldValue<long>(index);
 if(text!=null&&raw==last)return text;
 last=raw;
 if(PostgresTemporal.TryDateTime(raw,date,out var d))return text=FormatValue(d,previous,PostgresTemporal.Format);
 var extended=PostgresTemporal.Extended(raw,date);
 return text=extended==previous?previous:extended;
 };
 }
 internal static ReadValue ValueReader(Type type)=>Type.GetTypeCode(type) switch {
 TypeCode.Int32=>static(r,i,p)=>FormatValue(r.GetInt32(i),p),
 TypeCode.Int64=>static(r,i,p)=>FormatValue(r.GetInt64(i),p),
 TypeCode.Decimal=>static(r,i,p)=>FormatValue(r.GetDecimal(i),p,"G29"),
 TypeCode.DateTime=>DateReader(),
 TypeCode.Boolean=>static(r,i,p)=>r.GetBoolean(i).ToString(),
 TypeCode.String=>StringReader(),
 _=>static(r,i,p)=>Normalize(r.GetValue(i))
 };
 // 同じ値を文字列に作り直さず、正規化した文字列を完全一致で比較する。
 static string FormatValue<T>(T value,string? previous,string? format=null) where T:struct,ISpanFormattable {
 if(previous!=null) {
 Span<char> buffer=stackalloc char[64];
 if(value.TryFormat(buffer,out var length,format,CultureInfo.InvariantCulture))
 return buffer[..length].SequenceEqual(previous)?previous:new string(buffer[..length]);
 }
 return value.ToString(format,CultureInfo.InvariantCulture);
 }
 // 列ごとに直近の非NULL値だけを保持する。操作前の同じキーとの照合はReadRowsで行う。
 static ReadValue StringReader() {
 string? last=null;
 return (reader,index,_)=>{
 var value=reader.GetString(index);
 if(value!=last)last=value;
 return last;
 };
 }
 static ReadValue DateReader() {
 DateTime last=default;string? text=null;
 return (reader,index,previous)=>{
 var value=reader.GetDateTime(index);
 if(text!=null&&value==last)return text;
 last=value;return text=FormatValue(value,previous,"yyyy-MM-ddTHH:mm:ss.fffffff");
 };
 }
 public static async Task<(Snapshot Pg,Snapshot Sql)> CapturePair(string pgConnection,string sqlConnection,TableSpec pgSpec,TableSpec sqlSpec,
 Snapshot? pgPrevious=null,Snapshot? sqlPrevious=null,(long Pg,long Sql) expectedCounts=default,CancellationToken cancellationToken=default,
 IProgress<(bool Pg,int Count)>? progress=null) {
 using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
 async Task<Snapshot> Read(bool pg) {
 try {return await Task.Run(()=>Capture(pg,pg?pgConnection:sqlConnection,pg?pgSpec:sqlSpec,pg?pgPrevious:sqlPrevious,
 linked.Token,progress==null?null:new CaptureProgress(pg,progress),pg?expectedCounts.Pg:expectedCounts.Sql),linked.Token);}
 catch{linked.Cancel();throw;}
 }
 // 最大2接続。片側が失敗したらもう片側も中断し、両タスクの解放完了まで待ってから例外を返す。
 var p=Read(true);var s=Read(false);await Task.WhenAll(p,s);return(await p,await s);
 }
 sealed class CaptureProgress(bool pg,IProgress<(bool Pg,int Count)> progress):IProgress<int> {
 public void Report(int value)=>progress.Report((pg,value));
 }
 // 件数確認はCaptureとは別クエリ。間のDB更新でずれるため、最終的な件数表示にはSnapshot.Rows.Countを使う。
 public static async Task<long> CountRows(bool pg,string connection,TableSpec spec,CancellationToken cancellationToken=default) {
 var stage="接続";
 try {
 await using DbConnection db=pg?new NpgsqlConnection(connection):new SqlConnection(connection);
 await db.OpenAsync(cancellationToken);
 stage="件数確認";
 await using var command=CreateCountCommand(db,pg,spec);
 return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken),CultureInfo.InvariantCulture);
 } catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested) { throw; }
 catch(Exception) when(cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
 catch(FormatException) { throw; }
 catch(OverflowException) { throw; }
 catch(ComparisonConfigurationException) { throw; }
 catch(Exception e) { throw new CaptureFailureException(pg,stage,0,e); }
 }
 public static DbCommand CreateCountCommand(DbConnection db,bool pg,TableSpec spec)=>CreateQueryCommand(db,pg,spec,true);
 public static DbCommand CreateSelectCommand(DbConnection db,bool pg,TableSpec spec)=>CreateQueryCommand(db,pg,spec,false);
 static DbCommand CreateQueryCommand(DbConnection db,bool pg,TableSpec spec,bool count) {
 var cmd=db.CreateCommand();
 try {
 if(spec.FilterJoin is not ("AND" or "OR"))throw new InvalidOperationException("条件の結合方法が正しくありません。");
 string Resolve(string name)=>spec.Definition==null?name:spec.Definition.SingleOrDefault(c=>string.Equals(c.Name,name,StringComparison.OrdinalIgnoreCase))?.Name??throw new InvalidOperationException("DBに存在しない列は指定できません。");
 foreach(var name in spec.Keys.Concat(spec.Ignored).Concat(spec.MatchKeys??[]).Concat(spec.ComparisonIgnored??[]))Resolve(name);
 var selected=spec.Columns is {Length:>0} columns?columns.Concat(spec.Keys).Concat(spec.MatchKeys??[]).Select(Resolve).Distinct(StringComparer.OrdinalIgnoreCase).ToArray():[];
 if(selected.Any(string.IsNullOrWhiteSpace))throw new InvalidOperationException("取得列が正しくありません。");
 var projection=count?(pg?"COUNT(*)":"COUNT_BIG(*)"):selected.Length==0?"*":string.Join(", ",selected.Select(c=>Q(c,pg)));
 cmd.CommandTimeout=120;cmd.CommandText=$"SELECT {projection} FROM {Q(spec.Schema,pg)}.{Q(spec.Name,pg)}";
 var clauses=new List<string>();var conditions=spec.Conditions;
 if(spec.FilterJoins is {} joins&&(joins.Length!=Math.Max(0,conditions.Length-1)||joins.Any(j=>j is not ("AND" or "OR"))))throw new InvalidOperationException("条件の結合方法が正しくありません。");
 for(var i=0;i<conditions.Length;i++) {
 var filter=conditions[i];
 if(string.IsNullOrWhiteSpace(filter.Column)||!new[]{"=",">=","<=","範囲"}.Contains(filter.Operator))throw new InvalidOperationException("検索条件が正しくありません。");
 object Parse(string value)=>filter.Type switch {
 "文字列"=>value,
 "整数"=>long.Parse(value,CultureInfo.InvariantCulture),
 "小数"=>decimal.Parse(value,CultureInfo.InvariantCulture),
 "日時"=>DateTime.SpecifyKind(DateTime.ParseExact(value,new[]{"yyyy-MM-dd","yyyy-MM-dd HH:mm:ss","yyyy-MM-ddTHH:mm:ss","yyyy-MM-dd HH:mm:ss.FFFFFFF","yyyy-MM-ddTHH:mm:ss.FFFFFFF"},CultureInfo.InvariantCulture,DateTimeStyles.None),DateTimeKind.Unspecified),
 "GUID"=>Guid.Parse(value),
 _=>throw new InvalidOperationException("検索値の型が正しくありません。")};
 var columnName=Resolve(filter.Column);var definition=spec.Definition?.Single(c=>c.Name==columnName);
 void Add(string name,string value){var parameter=cmd.CreateParameter();parameter.ParameterName=name;parameter.Value=definition==null?Parse(value):definition.Parse(value);if(definition?.DatabaseType=="date")parameter.DbType=System.Data.DbType.Date;if(!pg&&definition?.DatabaseType=="datetime2")parameter.DbType=System.Data.DbType.DateTime2;cmd.Parameters.Add(parameter);}
 var suffix=i==0?"":i.ToString(CultureInfo.InvariantCulture);var valueName="filterValue"+suffix;var upperName="filterUpper"+suffix;
 Add(valueName,filter.Value);var column=Q(columnName,pg);
 if(filter.Operator=="範囲"){Add(upperName,filter.Upper);clauses.Add($"({column} BETWEEN @{valueName} AND @{upperName})");}
 else clauses.Add($"({column} {filter.Operator} @{valueName})");
 }
 // AND優先というSQLの規則をそのまま使う。左から順に全体へ括弧を付けるとUIと異なる意味になる。
 if(clauses.Count>0)cmd.CommandText+=" WHERE "+string.Concat(clauses.Select((clause,i)=>(i==0?"":" "+spec.JoinBefore(i)+" ")+clause));
 return cmd;
 }catch{cmd.Dispose();throw;}
 }
 public static List<Evidence> Compare(Snapshot pb,Snapshot pa,Snapshot sb,Snapshot sa,TableSpec spec,CancellationToken cancellationToken=default) {
 var columns=pb.Columns;
 var names=columns.ToHashSet(StringComparer.OrdinalIgnoreCase);
 int[] Map(Snapshot snapshot) {
 if(snapshot.Columns.Length!=columns.Length||!names.SetEquals(snapshot.Columns)||snapshot.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=columns.Length)throw new InvalidOperationException("列構成が一致しません。");
 var indexes=snapshot.Columns.Select((name,index)=>(name,index)).ToDictionary(x=>x.name,x=>x.index,StringComparer.OrdinalIgnoreCase);
 return columns.Select(c=>indexes[c]).ToArray();
 }
 var pm=Map(pa);var bm=Map(sb);var sm=Map(sa);var identity=Enumerable.Range(0,columns.Length).ToArray();
 var ignored=spec.Ignored.ToHashSet(StringComparer.OrdinalIgnoreCase);
 var active=identity.Where(i=>!ignored.Contains(columns[i])).ToArray();
 var comparisonIgnored=(spec.ComparisonIgnored??[]).ToHashSet(StringComparer.OrdinalIgnoreCase);
 var judged=active.Where(i=>!comparisonIgnored.Contains(columns[i])).ToArray();
 var matchIndexes=ComparisonIndexes(columns,spec);var businessMatching=matchIndexes.Length>0;
 if(businessMatching) {
 // 保存データや直接Compareする呼び出しにも同じ検証を適用する。行値はコピーしない。
 foreach(var (snapshot,map,database) in new[]{(pb,identity,"PostgreSQL 操作前"),(pa,pm,"PostgreSQL 操作後"),(sb,bm,"SQL Server 操作前"),(sa,sm,"SQL Server 操作後")}) {
 var indexes=matchIndexes.Select(i=>map[i]).ToArray();var seen=new HashSet<string?[]>(Math.Min(snapshot.Rows.Count,1_000_000),new RowKeyComparer(indexes));
 foreach(var row in snapshot.Rows.Values){cancellationToken.ThrowIfCancellationRequested();ValidateMatchingRow(row,indexes,seen,spec,database);}
 }
 }
 // 全件の集合・ソート・行コピーを避け、変更した主キーだけを保持する。
 var candidates=new HashSet<string>(StringComparer.Ordinal);
 void FindChanges(Snapshot before,Snapshot after,int[] beforeMap,int[] afterMap,HashSet<string> changedKeys) {
 if(before.Keyless||after.Keyless)return;
 var sameOrder=beforeMap.AsSpan().SequenceEqual(afterMap);
 var beforeActive=active.Select(i=>beforeMap[i]).ToArray();var afterActive=active.Select(i=>afterMap[i]).ToArray();
 // 取得順は保証されない。同じキーが続く間だけ辞書検索を省く。
 var cursor=after.Rows.GetEnumerator();
 var hasNext=cursor.MoveNext();
 var inStep=ReferenceEquals(after.Rows.Comparer,StringComparer.Ordinal)||ReferenceEquals(after.Rows.Comparer,EqualityComparer<string>.Default);
 var matched=0;
 foreach(var (key,row) in before.Rows) {
 cancellationToken.ThrowIfCancellationRequested();
 string?[]? next;
 if(inStep&&hasNext&&key==cursor.Current.Key){next=cursor.Current.Value;hasNext=cursor.MoveNext();}
 else {
  inStep=false;
  if(!after.Rows.TryGetValue(key,out next)){changedKeys.Add(key);continue;}
 }
 matched++;
 if(businessMatching)foreach(var i in matchIndexes)if(row[beforeMap[i]]!=next[afterMap[i]])
 throw ConfigurationError(spec,"操作前後でDB間の対応列が変わっています。変更されない列を選び、操作前から取得し直してください。");
 if(sameOrder&&ReferenceEquals(row,next))continue;
 if(sameOrder){foreach(var i in beforeActive)if(row[i]!=next[i]){changedKeys.Add(key);break;}}
 else{for(var i=0;i<beforeActive.Length;i++)if(row[beforeActive[i]]!=next[afterActive[i]]){changedKeys.Add(key);break;}}
 }
 // 同じ等値関係なら共通キーは重複しない。後の全キーを確認済みなら追加はない。
 cancellationToken.ThrowIfCancellationRequested();
 if(matched==after.Rows.Count&&ReferenceEquals(before.Rows.Comparer,after.Rows.Comparer))return;
 // 一致した先頭部分は前に存在する。最初の不一致を含む未確認の末尾だけで追加を探す。
 while(hasNext) {
 cancellationToken.ThrowIfCancellationRequested();
 var key=cursor.Current.Key;
 if(!before.Rows.ContainsKey(key))changedKeys.Add(key);
 hasNext=cursor.MoveNext();
 }
 }
 var sqlCandidates=new HashSet<string>(StringComparer.Ordinal);
 if((long)pb.Rows.Count+sb.Rows.Count>=1_000_000&&Environment.ProcessorCount>1) {
 try {
 Parallel.Invoke(new ParallelOptions{CancellationToken=cancellationToken,MaxDegreeOfParallelism=2},
 ()=>FindChanges(pb,pa,identity,pm,candidates),()=>FindChanges(sb,sa,bm,sm,sqlCandidates));
 }catch(AggregateException e) when(e.Flatten().InnerExceptions.All(error=>error is ComparisonConfigurationException)){throw e.Flatten().InnerExceptions[0];}
 }else{FindChanges(pb,pa,identity,pm,candidates);FindChanges(sb,sa,bm,sm,sqlCandidates);}
 var automatic=spec.AutoMatch&&!businessMatching;
 if(!businessMatching&&!automatic)candidates.UnionWith(sqlCandidates);
 int[]? Reorder(int[] map)=>map.AsSpan().SequenceEqual(identity)?null:map;
 var pgAfter=Reorder(pm);var sqlBefore=Reorder(bm);var sqlAfter=Reorder(sm);
 static string?[]? Row(Snapshot snapshot,string key,int[]? order)=>snapshot.Rows.TryGetValue(key,out var row)?Align(row,order):null;
 Change Pg(string key)=>Get(key,Row(pb,key,null),Row(pa,key,pgAfter));
 Change Sql(string key)=>Get(key,Row(sb,key,sqlBefore),Row(sa,key,sqlAfter));
 // 並列の候補抽出が終わった後だけ使う。結果には該当部分のコピーを渡す。
 var indexesBuffer=new int[active.Length];
 int[] Differences(int[] indexes,string?[]? left,string?[]? right) {
 var count=0;
 foreach(var i in indexes)if(left?[i]!=right?[i])indexesBuffer[count++]=i;
 return indexesBuffer.AsSpan(0,count).ToArray();
 }
 Change Get(string key,string?[]? b,string?[]? a) {
 var changed=b==null||a==null?active.ToArray():Differences(active,b,a);
 return new(key,b==null?(a==null?"変更なし":"追加"):a==null?"削除":changed.Length>0?"更新":"変更なし",b,a,changed);
 }
 var result=new List<Evidence>(candidates.Count);
 var balance=0;
 var missing=new Change("","変更なし",null,null,[]);
 void Add(string key,Change p,Change s,string[]? sortColumns=null) {
 // 自動比較だけは削除前の値も判定に使う。旧方式では削除同士のAfterは両方null。
 var pg=p.After??(automatic?p.Before:null);var sql=s.After??(automatic?s.Before:null);
 if(p.Operation=="変更なし")balance--;
 if(s.Operation=="変更なし")balance++;
 var diff=p.Operation!=s.Operation?judged:Differences(judged,pg,sql);
 result.Add(new(key,p,s,p.Operation==s.Operation&&diff.Length==0,diff,sortColumns));
 }
 if(automatic) {
 // 推定は変更行だけで行う。主キー・日時の差を対応付けから外しても、最終判定では必ず比較する。
 var excluded=AutomaticMatchingExcluded(spec).ToHashSet(StringComparer.OrdinalIgnoreCase);
 var stable=judged.Where(i=>!excluded.Contains(columns[i])).ToArray();
 var pk=KeylessChanges(pb,pa,null,pgAfter,active,stable,cancellationToken);
 var sk=KeylessChanges(sb,sa,sqlBefore,sqlAfter,active,stable,cancellationToken);
 // 推定した文字列の業務識別列はDB間の照合にも使う。採番候補となる数値・GUIDだけを照合材料から外す。
 var inferred=new[]{pk.Identity,sk.Identity}.Where(n=>n!=null&&(spec.Definition??[]).Any(c=>string.Equals(c.Name,n,StringComparison.OrdinalIgnoreCase)&&(c.Numeric||c.ValueType=="Guid"))).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
 stable=stable.Where(i=>!inferred.Contains(columns[i],StringComparer.OrdinalIgnoreCase)).ToArray();
 var p=pk.Changes??candidates.Order(StringComparer.Ordinal).Select(Pg).ToArray();
 var s=sk.Changes??sqlCandidates.Order(StringComparer.Ordinal).Select(Sql).ToArray();
 var sort=SortKeys(p,s,active,stable,cancellationToken);var sortNames=sort.Select(i=>columns[i]).ToArray();
 if(p.Length>1||s.Length>1) {
 var definitions=columns.Select(n=>(spec.Definition??[]).FirstOrDefault(c=>string.Equals(c.Name,n,StringComparison.OrdinalIgnoreCase))).ToArray();
 int CompareRows(Change a,Change b){cancellationToken.ThrowIfCancellationRequested();var ar=MatchRow(a);var br=MatchRow(b);
  foreach(var i in sort){var value=CompareSortValue(ar[i],br[i],definitions[i]);if(value!=0)return value;}
  // 同じソート値なら操作種別、全取得値で固定する。DBの返却順・内部の行番号は照合に使わない。
  var op=StringComparer.Ordinal.Compare(a.Operation,b.Operation);if(op!=0)return op;
  foreach(var i in active){var value=CompareSortValue(ar[i],br[i],definitions[i]);if(value!=0)return value;var exact=StringComparer.Ordinal.Compare(ar[i],br[i]);if(exact!=0)return exact;}return 0;
 }
 try{Array.Sort(p,CompareRows);Array.Sort(s,CompareRows);}catch(InvalidOperationException) when(cancellationToken.IsCancellationRequested){throw new OperationCanceledException(cancellationToken);}
 }
 for(var i=0;i<Math.Max(p.Length,s.Length);i++) {
 cancellationToken.ThrowIfCancellationRequested();var pg=i<p.Length?p[i]:missing;var sql=i<s.Length?s[i]:missing;
 Add(pg.Operation=="変更なし"?sql.Key:pg.Key,pg,sql,sortNames);
 }
 }else if(businessMatching) {
 Dictionary<string,List<Change>> Group(HashSet<string> keys,Func<string,Change> get) {
 var groups=new Dictionary<string,List<Change>>(StringComparer.Ordinal);
 foreach(var key in keys) {
 cancellationToken.ThrowIfCancellationRequested();var change=get(key);
 var values=MatchRow(change);var matchingKey=JsonKey(matchIndexes.Select(i=>values[i]).ToArray());
 if(!groups.TryGetValue(matchingKey,out var list))groups.Add(matchingKey,list=[]);list.Add(change);
 }return groups;
 }
 var pgGroups=Group(candidates,Pg);var sqlGroups=Group(sqlCandidates,Sql);
 foreach(var key in pgGroups.Keys.Concat(sqlGroups.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) {
 cancellationToken.ThrowIfCancellationRequested();var p=pgGroups.GetValueOrDefault(key)??[];var s=sqlGroups.GetValueOrDefault(key)??[];
 // 同じ業務キーで削除＋再追加が起きても両方を残す。まず同種の操作を照合し、残りは種別不一致として扱う。
 foreach(var change in p.ToArray()) {var index=s.FindIndex(c=>c.Operation==change.Operation);if(index<0)continue;Add(key,change,s[index]);p.Remove(change);s.RemoveAt(index);}
 for(var i=0;i<Math.Max(p.Count,s.Count);i++)Add(key,i<p.Count?p[i]:missing,i<s.Count?s[i]:missing);
 }
 }else foreach(var key in candidates.Order(StringComparer.Ordinal)) {
 cancellationToken.ThrowIfCancellationRequested();
 var p=Pg(key);var s=Sql(key);
 if(p.Operation=="変更なし"&&s.Operation=="変更なし")continue;
 // 変更検出とDB間の判定は独立。更新前や更新列が異なっても、操作後の取得値が同じなら一致。
 // 片側だけの操作は比較する変更行がないため、全対象列を不一致にする。
 Add(key,p,s);
 }
 // 件数が異なる表のサマリーと最終判定を揃える。差分行だけを走査し、全スナップショットは再走査しない。
 if(balance!=0)
 for(var i=0;i<result.Count;i++){cancellationToken.ThrowIfCancellationRequested();result[i]=result[i] with{Match=false,Different=judged};}
 return result;
 }
 public static (string Html,string Text,string SpreadsheetXml) Render(string[] columns,List<Evidence> evidence,TableSpec spec,Snapshot pb,Snapshot pa,Snapshot sb,Snapshot sa,bool spreadsheetOnly=false,CancellationToken cancellationToken=default) {
 using var book=new EvidenceWorkbook(spreadsheetOnly);
 return book.Render(columns,evidence,spec,cancellationToken);
 }
 // 保存されたXMLは旧形式を含むため、再描画せずに元のセルとスタイルを読む。
 public static EvidencePreview ReadPreview(string spreadsheetXml) {
  var rows=new List<PreviewCell[]>();var colors=new Dictionary<string,string>(StringComparer.Ordinal);var columns=0;
  using var reader=XmlReader.Create(new StringReader(spreadsheetXml),new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null});
  const string ns=EvidenceWorkbook.Namespace;
  var cells=new List<PreviewCell>();var inRow=false;
  string? lastStyle=null;var color="#ffffff";var value="";
  void AddCell()=>cells.Add(PreviewCell.Create(value,color,cells.Count==0?null:cells[^1]));
  // セルごとのReadSubtreeは大量の一時オブジェクトを作るため、同じReaderで終端まで走査する。
  while(!reader.EOF) {
   if(reader.NamespaceURI!=ns){reader.Read();continue;}
   var name=reader.LocalName;var type=reader.NodeType;
   if(type==XmlNodeType.Element&&name=="Style") {
    lastStyle=null; // 同じIDの再定義も次のセルから反映する。
    var id=reader.GetAttribute("ID",ns);using var style=reader.ReadSubtree();
    while(style.Read())if(style.NodeType==XmlNodeType.Element&&style.LocalName=="Interior"&&id!=null)colors[id]=style.GetAttribute("Color",ns)??"#ffffff";
   }else if(type==XmlNodeType.Element&&name=="Row") {
     cells.Clear();inRow=!reader.IsEmptyElement;if(!inRow)rows.Add([]);
   }else if(inRow) {
     if(type==XmlNodeType.Element&&name=="Cell") {
      var styleId=reader.GetAttribute("StyleID",ns)??"";
      if(styleId!=lastStyle){color=colors.GetValueOrDefault(styleId,"#ffffff");lastStyle=styleId;}
      value="";
      if(reader.IsEmptyElement)AddCell();
     }else if(type==XmlNodeType.Element&&name=="Data") {
      value=reader.ReadElementContentAsString();continue;
     }else if(type==XmlNodeType.EndElement&&name=="Cell")AddCell();
     else if(type==XmlNodeType.EndElement&&name=="Row") {
      columns=Math.Max(columns,cells.Count);rows.Add(cells.ToArray());inRow=false;
     }
   }
   reader.Read();
  }
  return new(rows.ToArray(),columns);
 }
 // 同じRenderで生成した表を1枚へ連結する。大量行をXMLツリーに展開せず、行単位でコピーする。
 public static string CombineSpreadsheetXml(IEnumerable<string> tables,CancellationToken cancellationToken=default) {
 const string ns=EvidenceWorkbook.Namespace;var output=new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
 using var writer=XmlWriter.Create(output,new XmlWriterSettings{OmitXmlDeclaration=true});
 writer.WriteStartElement("Workbook",ns);writer.WriteAttributeString("xmlns","ss",null,ns);
 var first=true;long rows=0;
 foreach(var xml in tables) {
 cancellationToken.ThrowIfCancellationRequested();
 if(!first){if(++rows>1048576)throw new InvalidOperationException(ExcelLimitError);writer.WriteStartElement("Row",ns);writer.WriteEndElement();}
 using var reader=XmlReader.Create(new StringReader(xml),new XmlReaderSettings{IgnoreWhitespace=true});
 while(!reader.EOF) {
 cancellationToken.ThrowIfCancellationRequested();
 if(reader.NodeType==XmlNodeType.Element&&reader.LocalName=="Styles") {
 if(first){writer.WriteNode(reader,true);writer.WriteStartElement("Worksheet",ns);writer.WriteAttributeString("ss","Name",ns,"Evidence");writer.WriteStartElement("Table",ns);first=false;}else reader.Skip();
 }else if(reader.NodeType==XmlNodeType.Element&&reader.LocalName=="Row") {
 if(++rows>1048576)throw new InvalidOperationException(ExcelLimitError);writer.WriteNode(reader,true);
 }else reader.Read();
 }
 }
 if(first)throw new InvalidOperationException("出力対象のテーブルがありません。");
 writer.WriteEndElement();writer.WriteEndElement();writer.WriteEndElement();writer.Flush();
 return output.ToString();
 }
 public static string ClipboardHtml(string fragment) {
 const string start="<!--StartFragment-->";const string end="<!--EndFragment-->";
 if(fragment.StartsWith("<html>",StringComparison.Ordinal)) fragment=fragment[(fragment.IndexOf("<body>")+6)..fragment.LastIndexOf("</body>")];
 var body="<html><body>"+start+fragment+end+"</body></html>";
 const string template="Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
 var offset=Encoding.UTF8.GetByteCount(string.Format(template,0,0,0,0));
 return string.Format(template,offset,offset+Encoding.UTF8.GetByteCount(body),offset+Encoding.UTF8.GetByteCount(body[..(body.IndexOf(start)+start.Length)]),offset+Encoding.UTF8.GetByteCount(body[..body.IndexOf(end)]))+body;
 }
}
