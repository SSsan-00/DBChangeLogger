using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Runtime.Versioning;
namespace DbEvidence;
public record SavedFilter(TableFilter Filter,string Join);
public record ResultSummary(string 主キー,string PG操作,string SQL操作,string 変更列,string 判定,string テーブル="");
public record TrackedTable(TableSpec PgSpec,TableSpec SqlSpec,Snapshot? PgBefore=null,Snapshot? SqlBefore=null,string Counts="") {
 public override string ToString()=>PgSpec.Name+(Counts.Length==0?"":"  "+Counts);
}
// DTO変更時はVersionとLoadの受け入れ条件も見直す。無条件に旧データを新仕様として解釈しない。
public record SavedSession(int Version,string ConnectionId,string Table,string Columns,string Ignored,SavedFilter[] Filters,
 TableSpec? PgSpec,TableSpec? SqlSpec,Snapshot? PgBefore,Snapshot? SqlBefore,string? SpreadsheetXml,ResultSummary[] Results,string Counts,string Status,string TableSearch="",TrackedTable[]? Targets=null,string[]? MatchKeys=null,string[]? ComparisonIgnored=null,bool AutoMatch=false);
public record SessionSaveProgress(string Stage,long Processed=0,long? Total=null);
[SupportedOSPlatform("windows")]
public static class SessionStore {
 public static string DefaultPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DBChangeLogger","session.bin");
 // 配列の各要素は標準のWriterに渡し、nullとエスケープを従来どおり出力する。
 static readonly JsonSerializerOptions WriteOptions=new(){Converters={new StringArrayWriter()}};
 sealed class StringArrayWriter:JsonConverter<string?[]> {
  public override void Write(Utf8JsonWriter writer,string?[] values,JsonSerializerOptions options) {
   writer.WriteStartArray();
   foreach(var value in values)writer.WriteStringValue(value);
   writer.WriteEndArray();
  }
  public override string?[] Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)=>throw new NotSupportedException();
 }
 // 形式: magic / DPAPI鍵長 / DPAPI鍵 / IV / 暗号化したBrotli(JSON) / HMAC-SHA256。
 // 大量スナップショットを丸ごと別バッファへ複製しないよう、圧縮・暗号化をストリームで行う。
 public static void Save(string path,SavedSession session)=>Save(path,session,CancellationToken.None);
 public static void Save(string path,SavedSession session,CancellationToken cancellationToken,IProgress<SessionSaveProgress>? progress=null) {
  cancellationToken.ThrowIfCancellationRequested();
  Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);var temporary=path+".tmp";
  var key=RandomNumberGenerator.GetBytes(64);
  try {
   using(var file=new FileStream(temporary,FileMode.Create,FileAccess.ReadWrite,FileShare.None,65536)) {
    using var aes=Aes.Create();aes.Key=key[..32];aes.GenerateIV();
    // 接続設定の共通鍵とは分離。取得データは同じWindowsユーザーだけが復号できる。
    var protectedKey=ProtectedData.Protect(key,null,DataProtectionScope.CurrentUser);
    using(var writer=new BinaryWriter(file,System.Text.Encoding.UTF8,true)){writer.Write(0x314C4244);writer.Write(protectedKey.Length);writer.Write(protectedKey);writer.Write(aes.IV);}
    progress?.Report(new("serialize"));
    using(var crypto=new CryptoStream(file,aes.CreateEncryptor(),CryptoStreamMode.Write,true))
     using(var compressed=new BrotliStream(crypto,CompressionLevel.Fastest,true))
      using(var checkedStream=new SaveWriteStream(compressed,cancellationToken,progress))JsonSerializer.Serialize(checkedStream,session,WriteOptions);
    cancellationToken.ThrowIfCancellationRequested();
    file.Position=0;var total=file.Length;using var mac=IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256,key[32..]);var buffer=new byte[65536];
    var timer=System.Diagnostics.Stopwatch.StartNew();progress?.Report(new("authenticate",0,total));
    while(file.Position<total){cancellationToken.ThrowIfCancellationRequested();var count=file.Read(buffer,0,(int)Math.Min(buffer.Length,total-file.Position));if(count==0)throw new EndOfStreamException();mac.AppendData(buffer,0,count);if(file.Position==count||timer.ElapsedMilliseconds>=150){progress?.Report(new("authenticate",file.Position,total));timer.Restart();}}
    progress?.Report(new("authenticate",total,total));
    cancellationToken.ThrowIfCancellationRequested();progress?.Report(new("flush"));cancellationToken.ThrowIfCancellationRequested();file.Write(mac.GetHashAndReset());file.Flush(true);
   }
   // 通知を受けたUIは中断ボタンを無効にする。最後の確認以降は置換を完了する。
   cancellationToken.ThrowIfCancellationRequested();progress?.Report(new("commit"));cancellationToken.ThrowIfCancellationRequested();
   // 書き込み完了後に同一フォルダー内で置換し、保存失敗で前回のファイルを壊さない。
   File.Move(temporary,path,true);
  } finally {CryptographicOperations.ZeroMemory(key);if(File.Exists(temporary))File.Delete(temporary);}
 }
 sealed class SaveWriteStream(Stream inner,CancellationToken token,IProgress<SessionSaveProgress>? progress):Stream {
  long written;bool reported;readonly System.Diagnostics.Stopwatch timer=System.Diagnostics.Stopwatch.StartNew();
  public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
  public override void Write(ReadOnlySpan<byte> buffer){token.ThrowIfCancellationRequested();inner.Write(buffer);written+=buffer.Length;if(!reported||timer.ElapsedMilliseconds>=150){reported=true;progress?.Report(new("serialize",written));timer.Restart();}}
  public override void Flush(){token.ThrowIfCancellationRequested();inner.Flush();}
  public override bool CanRead=>false;public override bool CanSeek=>false;public override bool CanWrite=>true;
  public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
  public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();
 }
 public static SavedSession Load(string path) {
  using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536);
  using var reader=new BinaryReader(file,System.Text.Encoding.UTF8,true);
  if(reader.ReadInt32()!=0x314C4244)throw new InvalidDataException();
  var length=reader.ReadInt32();if(length<=0||length>4096)throw new InvalidDataException();
  var wrapped=reader.ReadBytes(length);var iv=reader.ReadBytes(16);var start=file.Position;
  var key=ProtectedData.Unprotect(wrapped,null,DataProtectionScope.CurrentUser);
  try {
   if(key.Length!=64||iv.Length!=16||file.Length-start<=32)throw new InvalidDataException();
   // CBCには改ざん検出がないため、ヘッダーを含むHMACを復号・展開より先に検証する。
   var end=file.Length-32;file.Position=0;
   using var mac=IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256,key[32..]);var buffer=new byte[65536];
   while(file.Position<end){var count=file.Read(buffer,0,(int)Math.Min(buffer.Length,end-file.Position));if(count==0)throw new EndOfStreamException();mac.AppendData(buffer,0,count);}
   var tag=reader.ReadBytes(32);if(!CryptographicOperations.FixedTimeEquals(mac.GetHashAndReset(),tag))throw new CryptographicException();
   file.Position=start;using var limited=new LimitedReadStream(file,end-start);using var aes=Aes.Create();aes.Key=key[..32];aes.IV=iv;
   using var crypto=new CryptoStream(limited,aes.CreateDecryptor(),CryptoStreamMode.Read);using var compressed=new BrotliStream(crypto,CompressionMode.Decompress);
   using var arrays=new StringArrayReader();
   var resolver=new DefaultJsonTypeInfoResolver();
   resolver.Modifiers.Add(arrays.Configure);
   var options=new JsonSerializerOptions{TypeInfoResolver=resolver,Converters={arrays}};
   var session=JsonSerializer.Deserialize<SavedSession>(compressed,options)??throw new InvalidDataException();compressed.CopyTo(Stream.Null);
   if(session.Version is not (1 or 2 or 3 or 4 or 5))throw new InvalidDataException();return session;
  }finally{CryptographicOperations.ZeroMemory(key);}
 }
 // 読み込み1回だけで共有する。行ごとのListと拡張用配列を作らず、最後に行の配列だけを確定する。
 sealed class StringArrayReader:JsonConverter<string?[]>,IDisposable {
  Dictionary<string,string?[]>? previous;
  IEnumerator<KeyValuePair<string,string?[]>>? cursor;
  public void Dispose(){cursor=null;previous=null;}
  // 直前の辞書の同じ位置の行を文字列の候補にだけ使う。キーの読み込みや重複処理は標準のまま。
  public void Configure(JsonTypeInfo info) {
   if(info.Type!=typeof(Dictionary<string,string?[]>))return;
   info.OnDeserializing=_=>cursor=previous?.GetEnumerator();
   info.OnDeserialized=value=>{cursor=null;previous=(Dictionary<string,string?[]>)value;};
  }
  readonly List<string?> row=[];
  readonly string?[] values=new string?[1024];
  public override string?[] Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options) {
   if(reader.TokenType!=JsonTokenType.StartArray)throw new JsonException();
   var candidate=cursor?.MoveNext()==true?cursor.Current.Value:null;
   row.Clear();
   while(reader.Read()) {
    if(reader.TokenType==JsonTokenType.EndArray)return row.ToArray();
    if(reader.TokenType==JsonTokenType.Null){row.Add(null);continue;}
    if(reader.TokenType!=JsonTokenType.String)throw new JsonException();
    row.Add(ReadValue(ref reader,candidate));
   }
   throw new JsonException();
  }
  // 短い反復値だけを固定容量で共有。衝突時もデコード後の文字列が完全に一致する場合だけ再利用する。
  string ReadValue(ref Utf8JsonReader reader,string?[]? old) {
   if(reader.HasValueSequence||reader.ValueSpan.Length>128)return reader.GetString()!;
   Span<char> buffer=stackalloc char[128];
   // エスケープまたは非ASCIIが1バイトでもあれば、全体を標準の厳密なデコーダーに渡す。
   if(reader.ValueIsEscaped||System.Text.Ascii.ToUtf16(reader.ValueSpan,buffer,out var length)!=System.Buffers.OperationStatus.Done)
    length=reader.CopyString(buffer);
   var text=buffer[..length];
   if(old!=null&&row.Count<old.Length&&old[row.Count] is {} value&&text.SequenceEqual(value))return value;
   ref var slot=ref values[(uint)string.GetHashCode(text)%values.Length];
   if(slot!=null&&text.SequenceEqual(slot))return slot;
   return slot=new string(text);
  }
  public override void Write(Utf8JsonWriter writer,string?[] value,JsonSerializerOptions options)=>throw new NotSupportedException();
 }
 // 末尾のHMACを暗号文としてCryptoStreamへ渡すとパディング検証が失敗するため、読み取り範囲を制限する。
 sealed class LimitedReadStream(Stream inner,long remaining):Stream {
  public override int Read(byte[] buffer,int offset,int count){var n=inner.Read(buffer,offset,(int)Math.Min(count,remaining));remaining-=n;return n;}
  public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
  public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
  public override void Flush(){}public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
  public override void SetLength(long value)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
 }
}
