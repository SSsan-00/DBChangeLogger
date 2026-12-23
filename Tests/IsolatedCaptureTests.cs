using DbEvidence;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using Microsoft.Data.SqlClient;
using System.Data.Common;

namespace DbEvidenceTests;

// These tests create and delete uniquely named objects only in explicitly supplied isolated databases.
[TestClass, TestCategory("IsolatedDatabase")]
public class IsolatedCaptureTests {
 static string Connection(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
  ? value : throw new AssertInconclusiveException($"Supply {name} for an isolated test database.");
 static async Task Execute(DbConnection db,string sql) {
  await using var c=db.CreateCommand();c.CommandTimeout=120;c.CommandText=sql;await c.ExecuteNonQueryAsync();
 }
 sealed class Progress(Action<(bool Pg,int Count)> report):IProgress<(bool Pg,int Count)> {
  public void Report((bool Pg,int Count) value)=>report(value);
 }
 [TestMethod]
 public async Task CaptureAndPairReadHundredThousandAndCancelWithoutChangingBaseline() {
  var pg=Connection("DBCL_TEST_PG");var sql=Connection("DBCL_TEST_SQL");
  var name="dbcl_fixture_"+Guid.NewGuid().ToString("N");
  await using var p=new NpgsqlConnection(pg);await using var s=new SqlConnection(sql);
  await p.OpenAsync();await s.OpenAsync();
  var pgCreated=false;var sqlCreated=false;var viewCreated=false;
  try {
   await Execute(p,$"CREATE TABLE public.\"{name}\" (id integer PRIMARY KEY, label text, amount numeric(18,2), payload text)");pgCreated=true;
   await Execute(s,$"CREATE TABLE dbo.[{name}] (id int PRIMARY KEY, label nvarchar(50) NULL, amount decimal(18,2), payload nvarchar(1024))");sqlCreated=true;
   await Execute(p,$"INSERT INTO public.\"{name}\" SELECT i, CASE WHEN i%2=0 THEN NULL ELSE '日本語😀' END, i::numeric/100, repeat('幅',512) FROM generate_series(1,100000) i");
   await Execute(s,$"INSERT INTO dbo.[{name}] SELECT i, CASE WHEN i%2=0 THEN NULL ELSE N'日本語😀' END, CAST(i AS decimal(18,2))/100, REPLICATE(N'幅',512) FROM (SELECT TOP (100000) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS int) i FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c) n");
   var ps=new TableSpec("public",name,["id"],[]);var ss=new TableSpec("dbo",name,["id"],[]);
   Assert.AreEqual(100000L,await Engine.CountRows(true,pg,ps));
   var single=await Engine.Capture(true,pg,ps,expectedRows:7);
   Assert.AreEqual(100000,single.Rows.Count);
   Assert.AreEqual("日本語😀",single.Rows["[\"1\"]"][1]);Assert.IsNull(single.Rows["[\"2\"]"][1]);
   Assert.AreEqual(512,single.Rows["[\"100000\"]"][3]!.Length);
   var watch=System.Diagnostics.Stopwatch.StartNew();
   var (pb,sb)=await Engine.CapturePair(pg,sql,ps,ss,expectedCounts:(1,200000));
   watch.Stop();Console.WriteLine($"100k paired capture: {watch.Elapsed.TotalSeconds:F2} seconds");
   Assert.AreEqual(100000,pb.Rows.Count);Assert.AreEqual(100000,sb.Rows.Count);
   CollectionAssert.AreEqual(pb.Rows["[\"1\"]"],sb.Rows["[\"1\"]"]);
   using var cancel=new CancellationTokenSource();
   await Assert.ThrowsAsync<OperationCanceledException>(()=>Engine.CapturePair(pg,sql,ps,ss,pb,sb,cancellationToken:cancel.Token,
    progress:new Progress(v=>{if(v.Pg&&v.Count>=10000)cancel.Cancel();})));
   Assert.AreEqual(100000,pb.Rows.Count);Assert.AreEqual(100000,sb.Rows.Count);
   // Delay begins only after a substantial number of rows, exercising cancellation while streaming.
   await Execute(p,$"CREATE VIEW public.\"{name}_slow\" AS SELECT id,label,amount,payload, CASE WHEN id>20000 THEN pg_sleep(0.05)::text ELSE '' END AS delay FROM public.\"{name}\" ORDER BY id");viewCreated=true;
   using var slowCancel=new CancellationTokenSource(TimeSpan.FromSeconds(60));
   var reached=0;
   await Assert.ThrowsAsync<OperationCanceledException>(()=>Engine.CapturePair(pg,sql,ps with{Name=name+"_slow"},ss,
    cancellationToken:slowCancel.Token,progress:new Progress(v=>{if(v.Pg&&v.Count>=20000&&Interlocked.Exchange(ref reached,1)==0)slowCancel.CancelAfter(TimeSpan.FromSeconds(1));})));
   Assert.AreEqual(1,reached,"The slow stream must reach row 20,000 before cancellation.");
  } finally {
   if(viewCreated)await Execute(p,$"DROP VIEW public.\"{name}_slow\"");
   if(pgCreated)await Execute(p,$"DROP TABLE public.\"{name}\"");
   if(sqlCreated)await Execute(s,$"DROP TABLE dbo.[{name}]");
  }
 }
 [TestMethod]
 public async Task CursorHandlesBoundariesFiltersIsolationAndServerTimeout() {
  var pg=Connection("DBCL_TEST_PG");var name="dbcl_cursor_"+Guid.NewGuid().ToString("N");
  await using var setup=new NpgsqlConnection(pg);await setup.OpenAsync();var created=false;var view=false;
  try {
   await Execute(setup,$"CREATE TABLE public.\"{name}\" (id integer, payload text)");created=true;
   await Execute(setup,$"INSERT INTO public.\"{name}\" SELECT i,repeat('x',1024) FROM generate_series(1,40000) i");
   var spec=new TableSpec("public",name,["id"],[]);
   var filtered=spec with { Filter=new TableFilter("id","<=","5000","整数") };
   Assert.AreEqual(5000,(await Engine.Capture(true,pg,filtered,expectedRows:1)).Rows.Count);
   Assert.AreEqual(0,(await Engine.Capture(true,pg,spec with {Filter=new TableFilter("id",">=","999999","整数")},expectedRows:10000)).Rows.Count);
   var first=await Engine.Capture(true,pg,spec,expectedRows:50000);
   var again=await Engine.Capture(true,pg,spec,first,expectedRows:1);
   Assert.AreEqual(40000,again.Rows.Count);Assert.AreSame(first.Rows["[\"1\"]"],again.Rows["[\"1\"]"]);
   var keyless=await Engine.Capture(true,pg,spec with {Keys=[],AutoMatch=true});Assert.AreEqual(40000,keyless.Rows.Count);
   var changed=0;
   var stable=await Engine.Capture(true,pg,spec,progress:new IntProgress(n=>{
    if(n>=10000&&Interlocked.Exchange(ref changed,1)==0) {
     using var cmd=setup.CreateCommand();cmd.CommandText=$"UPDATE public.\"{name}\" SET payload='changed' WHERE id=20000; INSERT INTO public.\"{name}\" VALUES(40001,'new')";cmd.ExecuteNonQuery();
    }
   }));
   Assert.AreEqual(1,changed);Assert.AreEqual(40000,stable.Rows.Count);Assert.AreEqual(1024,stable.Rows["[\"20000\"]"][1]!.Length);Assert.IsFalse(stable.Rows.ContainsKey("[\"40001\"]"));
   await Execute(setup,$"INSERT INTO public.\"{name}\" VALUES(1,'duplicate')");
   var duplicate=await Assert.ThrowsExactlyAsync<CaptureFailureException>(()=>Engine.Capture(true,pg,spec));Assert.AreEqual("主キーが重複しています",duplicate.Reason);
   await Execute(setup,$"DELETE FROM public.\"{name}\" WHERE payload='duplicate'; INSERT INTO public.\"{name}\" VALUES(NULL,'null')");
   var nullKey=await Assert.ThrowsExactlyAsync<CaptureFailureException>(()=>Engine.Capture(true,pg,spec));Assert.AreEqual("主キーがNULLです",nullKey.Reason);
   await Execute(setup,$"DELETE FROM public.\"{name}\" WHERE id IS NULL");
   await Execute(setup,$"CREATE VIEW public.\"{name}_slow\" AS SELECT id,payload,CASE WHEN id%1000=0 THEN pg_sleep(0.05)::text ELSE '' END AS delay FROM public.\"{name}\"");view=true;
   var timed=new NpgsqlConnectionStringBuilder(pg){Options="-c statement_timeout=1000"}.ConnectionString;
   await using(var direct=new NpgsqlConnection(timed)) {
    await direct.OpenAsync();await using var command=direct.CreateCommand();command.CommandTimeout=120;command.CommandText=$"SELECT * FROM public.\"{name}_slow\"";
    var error=await Assert.ThrowsExactlyAsync<PostgresException>(async()=>{await using var reader=await command.ExecuteReaderAsync();while(await reader.ReadAsync()){} });
    Assert.AreEqual("57014",error.SqlState);
    var safe=new CaptureFailureException(true,"行の読み取り",0,error);StringAssert.Contains(safe.Reason,"中断");Assert.IsFalse(safe.ToString().Contains(error.MessageText,StringComparison.Ordinal));
   }
   var observed=0;var slow=await Engine.Capture(true,timed,spec with{Name=name+"_slow"},progress:new IntProgress(n=>observed=Math.Max(observed,n)));
   Assert.AreEqual(40001,slow.Rows.Count);Assert.IsTrue(observed>=10000);
   using var cts=new CancellationTokenSource();
   await Assert.ThrowsAsync<OperationCanceledException>(()=>Engine.Capture(true,pg,spec with{Name=name+"_slow"},cancellationToken:cts.Token,progress:new IntProgress(n=>{if(n>=10000)cts.Cancel();})));
  } finally { if(view)await Execute(setup,$"DROP VIEW public.\"{name}_slow\"");if(created)await Execute(setup,$"DROP TABLE public.\"{name}\""); }
 }
 sealed class IntProgress(Action<int> action):IProgress<int> { public void Report(int value)=>action(value); }
 [TestMethod]
 public async Task FailureDetailsNeverExposeConnectionOrDriverMessage() {
  const string secret="sensitive-marker-please-do-not-display";
  var spec=new TableSpec("public","unused",["id"],[]);
  var error=await Assert.ThrowsExactlyAsync<CaptureFailureException>(()=>Engine.Capture(true,$"invalid={secret}",spec));
  Assert.AreEqual("PostgreSQL",error.Provider);Assert.AreEqual("接続",error.Stage);Assert.AreEqual(0,error.CompletedRows);
  Assert.IsFalse(error.ToString().Contains(secret,StringComparison.Ordinal));
 }
}
