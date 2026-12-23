using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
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
 // 置換元のファイルIDも記録する。同じ長さ・更新日時で別ファイルに差し替えられても再保存する。
 [DllImport("kernel32.dll")]
 static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInformation info);
 [StructLayout(LayoutKind.Sequential)]
 struct FileInformation {
  public uint Attributes;
  public System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;
  public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
 }
 public readonly record struct FileStamp(uint Volume,ulong Id,ulong Length,ulong WriteTime) {
  public static FileStamp? Read(string path) {
   try {
    using var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read);
    if(!GetFileInformationByHandle(handle,out var info)||(info.IndexHigh|info.IndexLow)==0)return null;
    static ulong Pair(uint high,uint low)=>((ulong)high<<32)|low;
    return new(info.Volume,Pair(info.IndexHigh,info.IndexLow),Pair(info.SizeHigh,info.SizeLow),Pair((uint)info.Write.dwHighDateTime,(uint)info.Write.dwLowDateTime));
   }catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}
  }
 }
 // 形式: magic / DPAPI鍵長 / DPAPI鍵 / IV / 暗号化したBrotli(JSON) / HMAC-SHA256。
 // 大量スナップショットを丸ごと別バッファへ複製しないよう、圧縮・暗号化をストリームで行う。
 public static void Save(string path,SavedSession session)=>Save(path,session,CancellationToken.None);
 public static void Save(string path,SavedSession session,CancellationToken cancellationToken,IProgress<SessionSaveProgress>? progress=null)
  =>SaveWithStamp(path,session,cancellationToken,progress);
 public static FileStamp? SaveWithStamp(string path,SavedSession session,CancellationToken cancellationToken,IProgress<SessionSaveProgress>? progress) {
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
    var tag=Authenticate(file,file.Length,key,cancellationToken,progress);
    progress?.Report(new("flush"));cancellationToken.ThrowIfCancellationRequested();file.Write(tag);file.Flush(true);
   }
   var stamp=FileStamp.Read(temporary);
   // 通知を受けたUIは中断ボタンを無効にする。最後の確認以降は置換を完了する。
   cancellationToken.ThrowIfCancellationRequested();progress?.Report(new("commit"));cancellationToken.ThrowIfCancellationRequested();
   // 書き込み完了後に同一フォルダー内で置換し、保存失敗で前回のファイルを壊さない。
   File.Move(temporary,path,true);
   return stamp;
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
 static byte[] Authenticate(FileStream file,long total,byte[] key,CancellationToken token,IProgress<SessionSaveProgress>? progress) {
  file.Position=0;
  using var mac=IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256,key[32..]);
  var buffer=new byte[65536];var timer=progress==null?null:System.Diagnostics.Stopwatch.StartNew();
  progress?.Report(new("authenticate",0,total));
  long processed=0;
  while(processed<total) {
   token.ThrowIfCancellationRequested();
   var count=file.Read(buffer,0,(int)Math.Min(buffer.Length,total-processed));
   if(count==0)throw new EndOfStreamException();
   mac.AppendData(buffer,0,count);
   processed+=count;
   if(timer!=null&&(processed==count||timer.ElapsedMilliseconds>=150||processed==total)) {
    progress!.Report(new("authenticate",processed,total));timer.Restart();
   }
  }
  token.ThrowIfCancellationRequested();
  return mac.GetHashAndReset();
 }
 public static SavedSession Load(string path)=>Load(path,CancellationToken.None);
 public static SavedSession Load(string path,CancellationToken token,IProgress<SessionSaveProgress>? progress=null) {
  token.ThrowIfCancellationRequested();
  using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536);
  using var reader=new BinaryReader(file,System.Text.Encoding.UTF8,true);
  if(reader.ReadInt32()!=0x314C4244)throw new InvalidDataException();
  var length=reader.ReadInt32();if(length<=0||length>4096)throw new InvalidDataException();
  var wrapped=reader.ReadBytes(length);var iv=reader.ReadBytes(16);var start=file.Position;
  var key=ProtectedData.Unprotect(wrapped,null,DataProtectionScope.CurrentUser);
  try {
   if(key.Length!=64||iv.Length!=16||file.Length-start<=32)throw new InvalidDataException();
   // CBCには改ざん検出がないため、ヘッダーを含むHMACを復号・展開より先に検証する。
   var end=file.Length-32;
   var expected=Authenticate(file,end,key,token,progress);
   var tag=reader.ReadBytes(32);if(!CryptographicOperations.FixedTimeEquals(expected,tag))throw new CryptographicException();
   file.Position=start;
   using var limited=token.CanBeCanceled||progress!=null
    ?new RestoreReadStream(file,end-start,token,progress):new LimitedReadStream(file,end-start);
   using var aes=Aes.Create();aes.Key=key[..32];aes.IV=iv;
   using var crypto=new CryptoStream(limited,aes.CreateDecryptor(),CryptoStreamMode.Read);using var compressed=new BrotliStream(crypto,CompressionMode.Decompress);
   using var arrays=new StringArrayReader();
   var resolver=new DefaultJsonTypeInfoResolver();
   resolver.Modifiers.Add(arrays.Configure);
   var options=new JsonSerializerOptions{TypeInfoResolver=resolver,Converters={arrays}};
   var session=JsonSerializer.Deserialize<SavedSession>(compressed,options)??throw new InvalidDataException();compressed.CopyTo(Stream.Null);
   token.ThrowIfCancellationRequested();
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
 class LimitedReadStream(Stream inner,long remaining):Stream {
  public override int Read(byte[] buffer,int offset,int count){var n=inner.Read(buffer,offset,(int)Math.Min(count,remaining));remaining-=n;return n;}
  public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
  public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
  public override void Flush(){}public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
  public override void SetLength(long value)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
 }
 sealed class RestoreReadStream(Stream inner,long total,CancellationToken token,IProgress<SessionSaveProgress>? progress):LimitedReadStream(inner,total) {
  readonly long size=total;
  long read;
  readonly System.Diagnostics.Stopwatch? timer=progress==null?null:System.Diagnostics.Stopwatch.StartNew();
  public override int Read(byte[] buffer,int offset,int count){
   token.ThrowIfCancellationRequested();
   var n=base.Read(buffer,offset,count);
   if(progress==null||n==0)return n;
   read+=n;
   if(read==n||timer!.ElapsedMilliseconds>=150||read==size){
    progress.Report(new("restore",read,size));timer!.Restart();token.ThrowIfCancellationRequested();
   }
   return n;
  }
 }
}
