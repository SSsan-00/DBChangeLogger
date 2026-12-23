using DbEvidence;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
namespace DbEvidenceTests;
[TestClass]
public class SessionStoreTests {
 sealed class InlineProgress(Action<SessionSaveProgress> action):IProgress<SessionSaveProgress> {public void Report(SessionSaveProgress progress)=>action(progress);}
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void SavedFileStampDetectsReplacementWithSameLengthAndWriteTime() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows のファイル ID を検証します。");return;}
  var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  var state=new SavedSession(5,"test","table","","",[],null,null,null,null,null,[],"","");
  try {
   var stamp=SessionStore.SaveWithStamp(path,state,default,null);
   Assert.IsTrue(stamp.HasValue);
   Assert.AreEqual(stamp,SessionStore.FileStamp.Read(path));
   var time=File.GetLastWriteTimeUtc(path);
   var bytes=File.ReadAllBytes(path);bytes[^1]^=1;
   File.WriteAllBytes(path+".other",bytes);File.SetLastWriteTimeUtc(path+".other",time);
   File.Move(path+".other",path,true);
   Assert.AreEqual(time,File.GetLastWriteTimeUtc(path));
   Assert.AreNotEqual(stamp,SessionStore.FileStamp.Read(path));
   File.Delete(path);Assert.IsNull(SessionStore.FileStamp.Read(path));
  }finally{File.Delete(path);File.Delete(path+".other");}
 }
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void CancellationDuringWritingOrAuthenticationKeepsPreviousFile() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows DPAPIの検証です。");return;}
  var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  var rows=Enumerable.Range(0,12000).ToDictionary(i=>i.ToString(),i=>new string?[]{i.ToString(),new string('x',80)});
  var state=new SavedSession(5,"test","old","","",[],null,null,new Snapshot(["id"],rows,DateTimeOffset.UnixEpoch),null,null,[],"","");
  try {
   SessionStore.Save(path,state);var original=File.ReadAllBytes(path);
   foreach(var stage in new[]{"serialize","authenticate","flush"}) {
    using var cancellation=new CancellationTokenSource();var observed=false;
    var progress=new InlineProgress(p=>{if(p.Stage==stage&&(p.Processed>0||stage=="flush")){observed=true;if(stage=="authenticate")Assert.IsTrue(p.Total>=p.Processed);cancellation.Cancel();}});
    Assert.Throws<OperationCanceledException>(()=>SessionStore.Save(path,state with{Table="new"},cancellation.Token,progress));
    Assert.IsTrue(observed,stage);CollectionAssert.AreEqual(original,File.ReadAllBytes(path));Assert.IsFalse(File.Exists(path+".tmp"));Assert.AreEqual("old",SessionStore.Load(path).Table);
   }
   using var atCommit=new CancellationTokenSource();
   Assert.Throws<OperationCanceledException>(()=>SessionStore.Save(path,state with{Table="new"},atCommit.Token,new InlineProgress(p=>{if(p.Stage=="commit")atCommit.Cancel();})));
   CollectionAssert.AreEqual(original,File.ReadAllBytes(path));Assert.IsFalse(File.Exists(path+".tmp"));
   var updates=new List<SessionSaveProgress>();
   SessionStore.Save(path,state with{Table="new"},CancellationToken.None,new InlineProgress(updates.Add));
   CollectionAssert.AreEqual(new[]{"serialize","authenticate","flush","commit"},updates.Select(p=>p.Stage).Distinct().ToArray());
   foreach(var phase in updates.GroupBy(p=>p.Stage)) {
    var counts=phase.Select(p=>p.Processed).ToArray();
    CollectionAssert.AreEqual(counts.Order().ToArray(),counts);
   }
   var verified=updates.Last(p=>p.Stage=="authenticate");Assert.AreEqual(verified.Total,verified.Processed);
   Assert.AreEqual("new",SessionStore.Load(path).Table);Assert.IsFalse(File.Exists(path+".tmp"));
  }finally{File.Delete(path);}
 }
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void RestoreCancellationAndTamperingNeverPublishPartialRows() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows DPAPIの検証です。");return;}
  var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  var rows=Enumerable.Range(0,30000).ToDictionary(i=>i.ToString(),i=>new string?[]{
   i.ToString(),"10000-01-01T12:34:56.1234560",i%2==0?null:"",i%3==0?"\\n":"\n"});
  var left=new Snapshot(["id","date","label","text"],rows,DateTimeOffset.UnixEpoch);
  var right=left with{Rows=rows.Reverse().Take(10002).ToDictionary()};
  var state=new SavedSession(5,"test","old","","",[],null,null,left,right,null,[],"","");
  try {
   SessionStore.Save(path,state);var original=File.ReadAllBytes(path);
   // 中断済みならファイルを開く前に、呼び出し元のトークンで終了する。
   var canceled=new CancellationToken(true);
   var early=Assert.Throws<OperationCanceledException>(()=>SessionStore.Load(path+".missing",canceled));
   Assert.AreEqual(canceled,early.CancellationToken);
   foreach(var stage in new[]{"authenticate","restore"}) {
    using var cts=new CancellationTokenSource();
    var progress=new InlineProgress(p=>{if(p.Stage==stage&&p.Processed>0)cts.Cancel();});
    var error=Assert.Throws<OperationCanceledException>(()=>SessionStore.Load(path,cts.Token,progress));
    Assert.AreEqual(cts.Token,error.CancellationToken);
    CollectionAssert.AreEqual(original,File.ReadAllBytes(path));
   }
   var events=new List<SessionSaveProgress>();
   var actual=SessionStore.Load(path,default,new InlineProgress(events.Add));
   Assert.AreEqual(JsonSerializer.Serialize(state),JsonSerializer.Serialize(actual));
   var start=8+BitConverter.ToInt32(original,4)+16;
   var end=original.Length-32;
   foreach(var (stage,total) in new[]{("authenticate",end),("restore",end-start)}) {
    var phase=events.Where(p=>p.Stage==stage).ToArray();
    Assert.IsTrue(phase.Length>0&&phase.All(p=>p.Total==total&&p.Processed>=0));
    Assert.IsTrue(phase.Select(p=>p.Processed).SequenceEqual(phase.Select(p=>p.Processed).Order()));
    Assert.AreEqual((long)total,phase[^1].Processed);
   }
   Assert.IsTrue(events.FindLastIndex(p=>p.Stage=="authenticate")<events.FindIndex(p=>p.Stage=="restore"));
   // IV、暗号文、タグの各1ビット変更で復号前に失敗すること。
   foreach(var offset in new[]{start-1,start,end-1,end,original.Length-1}) {
    var changed=original.ToArray();changed[offset]^=1;File.WriteAllBytes(path,changed);
    events.Clear();
    Assert.ThrowsExactly<CryptographicException>(()=>SessionStore.Load(path,default,new InlineProgress(events.Add)));
    Assert.IsFalse(events.Any(p=>p.Stage=="restore"));
   }
  }finally{File.Delete(path);}
 }
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void GeneratedRowsShareOnlyExactStringsAcrossSnapshots() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows DPAPIの検証です。");return;}
  var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  // 1024枠で必ず衝突する2値を見つけ、直前の行とキャッシュの双方に異なる候補を置く。
  var pair=Enumerable.Range(0,1025).Select(i=>"値"+i).GroupBy(s=>(uint)s.GetHashCode()%1024).First(g=>g.Count()>1).ToArray();
  string?[] values=[null,""," ",pair[0],pair[1],"é","e\u0301","A","a","😀\0\r\n\"\\",new string('x',128),new string('x',129)];
  var random=new Random(128);
  var left=new Dictionary<string,string?[]> {["first"]=[pair[0],null,"",pair[1]]};
  var right=new Dictionary<string,string?[]> {["first"]=[pair[0],"",null,pair[0]]};
  for(var i=0;i<2000;i++) {
   var key=JsonSerializer.Serialize(new[]{"表😀",i.ToString()});
   var row=Enumerable.Range(0,random.Next(1,13)).Select(_=>values[random.Next(values.Length)]).ToArray();
   left.Add(key,row);
   if(i%7!=0)right.Add(key,i%3==0?row:row.Reverse().Skip(1).ToArray());
  }
  left.Add("evict",[pair[1]]);
  var spec=new TableSpec("public","t",["id"],[]);
  Snapshot Make(Dictionary<string,string?[]> rows)=>new(["id"],rows,DateTimeOffset.UnixEpoch);
  var state=new SavedSession(5,"test","t","","",[],null,null,null,null,null,[],"","",
   Targets:[new(spec,spec,Make(left),Make(right)),new(spec,spec,Make(right.Reverse().ToDictionary()),Make(left))]);
  try {
   SessionStore.Save(path,state);
   var loaded=SessionStore.Load(path);
   Assert.AreEqual(JsonSerializer.Serialize(state),JsonSerializer.Serialize(loaded));
   var table=loaded.Targets![0];
   var a=table.PgBefore!.Rows["first"];var b=table.SqlBefore!.Rows["first"];
   Assert.AreNotSame(a,b);Assert.AreSame(a[0],b[0]);
   Assert.AreNotSame(table.PgBefore.Rows["first"],loaded.Targets[1].SqlBefore!.Rows["first"]);
  }finally{File.Delete(path);}
 }

 // Saveを通さず旧版の省略項目、重複プロパティ、不正なUTF-8を含む認証済み入力を作る。
 [SupportedOSPlatform("windows")]
 static void WriteFixture(string path,byte[] json) {
  using var compressed=new MemoryStream();
  using(var stream=new BrotliStream(compressed,CompressionLevel.Fastest,true))stream.Write(json);
  var key=RandomNumberGenerator.GetBytes(64);
  try {
   var wrapped=ProtectedData.Protect(key,null,DataProtectionScope.CurrentUser);
   using var aes=Aes.Create();aes.Key=key[..32];
   using var file=new MemoryStream();using var writer=new BinaryWriter(file);
   writer.Write(0x314C4244);writer.Write(wrapped.Length);writer.Write(wrapped);writer.Write(aes.IV);
   writer.Write(aes.EncryptCbc(compressed.ToArray(),aes.IV));
   writer.Write(HMACSHA256.HashData(key[32..],file.ToArray()));
   File.WriteAllBytes(path,file.ToArray());
  }finally{CryptographicOperations.ZeroMemory(key);}
 }
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void AuthenticatedLegacyJsonPreservesDuplicateSemanticsAndRejectsInvalidValues() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows DPAPIの検証です。");return;}
  var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  const string json="""
   {"Version":1,"PgBefore":{"Rows":{"x":["日本語","😀"],"y":["a"]}},
    "SqlBefore":{"Rows":{"x":["old"],"\u0078":["\u65e5本語","😀"],"X":[],"y":[null,""]}}}
   """;
  try {
   WriteFixture(path,Encoding.UTF8.GetBytes(json));
   var actual=SessionStore.Load(path);
   Assert.AreEqual(JsonSerializer.Serialize(JsonSerializer.Deserialize<SavedSession>(json)),JsonSerializer.Serialize(actual));
   Assert.IsNull(actual.Targets);
   foreach(var bad in new[]{"42","{}","[null]", "\"\\uD800\""}) {
    WriteFixture(path,Encoding.UTF8.GetBytes(json.Replace("\"old\"",bad)));
    Assert.ThrowsExactly<JsonException>(()=>SessionStore.Load(path));
   }
   var bytes=Encoding.UTF8.GetBytes(json);bytes[bytes.AsSpan().IndexOf("old"u8)]=0xff;
   WriteFixture(path,bytes);
   Assert.ThrowsExactly<JsonException>(()=>SessionStore.Load(path));
   WriteFixture(path,"""{"Version":6}"""u8.ToArray());
   Assert.ThrowsExactly<InvalidDataException>(()=>SessionStore.Load(path));
  }finally{File.Delete(path);}
 }
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void RestoreKeepsIndependentArraysEscapesAndExactValuesAcrossBufferBoundaries() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows DPAPIの検証です。");return;}
  var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  var rows=new Dictionary<string,string?[]>(StringComparer.Ordinal);
  for(var i=0;i<4096;i++)rows.Add(i.ToString(),[i.ToString(),null,"","NULL","a","A","\r\n\"\\日本語😀"]);
  rows.Add("x",[new string('長',70000)]);rows.Add("X",[]);rows.Add("repeat",["同値","同値"]);
  var snapshot=new Snapshot(["A","B","C","D","E","F","G"],rows,DateTimeOffset.UtcNow);
  var state=new SavedSession(5,"test","t","","",[],null,null,snapshot,null,null,[],"","");
  try {
   SessionStore.Save(path,state);
   var restored=SessionStore.Load(path).PgBefore!.Rows;
   Assert.AreEqual(rows.Count,restored.Count);
   foreach(var (key,values) in rows)CollectionAssert.AreEqual(values,restored[key]);
   Assert.AreNotSame(restored["0"],restored["1"]);
   Assert.AreSame(restored["repeat"][0],restored["repeat"][1]);
   // 書き込み完了後の置換に失敗しても一時ファイルを残さない。
   using(File.OpenRead(path)) {
    var error=Assert.Throws<Exception>(()=>SessionStore.Save(path,state with{Table="other"}));
    Assert.IsTrue(error is IOException or UnauthorizedAccessException);
   }
   Assert.IsFalse(File.Exists(path+".tmp"));
   // 一時ファイルを作れない場合も元のセッションは読み込める。
   Directory.CreateDirectory(path+".tmp");
   Assert.ThrowsExactly<UnauthorizedAccessException>(()=>SessionStore.Save(path,state with{Table="other"}));
   Assert.AreEqual("t",SessionStore.Load(path).Table);
  }finally{File.Delete(path);if(Directory.Exists(path+".tmp"))Directory.Delete(path+".tmp");}
 }
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void OldAndTwoTableEvidenceRestoreWithoutReformatting() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows DPAPIの検証です。");return;}
  var d=DemoEvidence.CreateSingleUpdate();var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  var current=Engine.Render(d.PgBefore.Columns,Engine.Compare(d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,d.Spec),d.Spec,d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,true).SpreadsheetXml;
  const string old="<Workbook xmlns='urn:schemas-microsoft-com:office:spreadsheet'><Worksheet><Table><Row><Cell><Data>旧形式</Data></Cell></Row></Table></Worksheet></Workbook>";
  try {
   foreach(var xml in new[]{old,current}) {
    var state=new SavedSession(5,"hash",d.Spec.Name,"","",[],d.Spec,d.Spec,d.PgBefore,d.SqlBefore,xml,[],"","",Targets:[new(d.Spec,d.Spec,d.PgBefore,d.SqlBefore)]);
    SessionStore.Save(path,state);var restored=SessionStore.Load(path);Assert.AreEqual(xml,restored.SpreadsheetXml);
    CollectionAssert.AreEqual(d.PgBefore.Rows["[\"1\"]"],restored.Targets![0].PgBefore!.Rows["[\"1\"]"]);
    var preview=Engine.ReadPreview(restored.SpreadsheetXml!);
    Assert.AreEqual(xml==old?0:1,preview.Rows.Count(r=>r.FirstOrDefault()?.Value=="操作前"));
    Assert.AreEqual(xml==old?0:1,preview.Rows.Count(r=>r.FirstOrDefault()?.Value=="操作後"));
   }
  }finally{File.Delete(path);}
 }
 [TestMethod]
 [SupportedOSPlatform("windows")]
 public void SessionRoundTripPreservesSnapshotsFiltersAndResultAndRejectsTampering() {
  if(!OperatingSystem.IsWindows()){Assert.Inconclusive("Windows DPAPIの検証です。");return;}
  var d=DemoEvidence.Create();var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
  var spec=d.Spec with{Definition=[new("id","Int32","integer"),new("name","String","text")]};
  var other=spec with{Name="orders",Filters=[new("id",">=","100","数値")],Columns=["id","amount"],Ignored=[],MatchKeys=["name"],ComparisonIgnored=["id"],BusinessIdentity=true};
  spec=spec with{AutoMatch=true,AutoMatchExcluded=["id","registered"]};
  var state=new SavedSession(5,"hash",d.Spec.Name,"name,amount","stamp",[new(new("name","=","  tester  "),"OR")],spec,spec,d.PgBefore with{Keyless=true},d.SqlBefore,"<xml>00123=1+1</xml>",[new("1","更新","変更なし","amount","不一致",spec.Name)],"7件","結果","demo",[new(spec,spec,d.PgBefore,d.SqlBefore,"7件"),new(other,other,d.PgBefore,d.SqlBefore,"2件")],["name"],["id"],true);
  try {
   SessionStore.Save(path,state);var restored=SessionStore.Load(path);
   Assert.AreEqual(state.SpreadsheetXml,restored.SpreadsheetXml);Assert.AreEqual(state.Filters[0],restored.Filters[0]);
   Assert.IsTrue(restored.PgBefore!.Keyless);
   CollectionAssert.AreEqual(state.PgBefore!.Columns,restored.PgBefore!.Columns);
   foreach(var row in state.PgBefore.Rows)CollectionAssert.AreEqual(row.Value,restored.PgBefore.Rows[row.Key]);
   Assert.AreEqual(state.Results[0],restored.Results[0]);
   Assert.IsTrue(restored.AutoMatch);Assert.IsTrue(restored.Targets![0].PgSpec.AutoMatch);CollectionAssert.AreEqual(spec.AutoMatchExcluded!,restored.Targets[0].PgSpec.AutoMatchExcluded!);
   Assert.AreEqual("demo",restored.TableSearch);CollectionAssert.AreEqual(spec.Definition!,restored.PgSpec!.Definition!);
   Assert.AreEqual(2,restored.Targets!.Length);Assert.AreEqual("orders",restored.Targets[1].PgSpec.Name);
   CollectionAssert.AreEqual(other.Conditions,restored.Targets[1].PgSpec.Conditions);CollectionAssert.AreEqual(other.Columns!,restored.Targets[1].PgSpec.Columns!);
   CollectionAssert.AreEqual(state.MatchKeys!,restored.MatchKeys!);CollectionAssert.AreEqual(state.ComparisonIgnored!,restored.ComparisonIgnored!);
   CollectionAssert.AreEqual(other.MatchKeys!,restored.Targets[1].PgSpec.MatchKeys!);CollectionAssert.AreEqual(other.ComparisonIgnored!,restored.Targets[1].PgSpec.ComparisonIgnored!);Assert.IsTrue(restored.Targets[1].PgSpec.BusinessIdentity);
   CollectionAssert.AreEqual(d.PgBefore.Rows["[\"1\"]"],restored.Targets[1].PgBefore!.Rows["[\"1\"]"]);
   SessionStore.Save(path,state with{Version=1,Targets=null});Assert.IsNull(SessionStore.Load(path).Targets);
   SessionStore.Save(path,state with{Version=2,MatchKeys=null,ComparisonIgnored=null});Assert.IsNull(SessionStore.Load(path).MatchKeys);
   SessionStore.Save(path,state with{Version=3,AutoMatch=false});Assert.IsFalse(SessionStore.Load(path).AutoMatch);
   SessionStore.Save(path,state with{Version=4});Assert.AreEqual(4,SessionStore.Load(path).Version);
   SessionStore.Save(path,state);
   var bytes=File.ReadAllBytes(path);bytes[^40]^=1;File.WriteAllBytes(path,bytes);
   Assert.ThrowsExactly<CryptographicException>(()=>SessionStore.Load(path));
  }finally{File.Delete(path);}
 }
}
