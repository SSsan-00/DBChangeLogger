using System.Collections;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using DbEvidence;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;

namespace DbEvidenceTests;

[TestClass]
public sealed class ThreeMillionTests
{
    const int Count=3_000_000;
    static readonly string[] Columns=["id","code","amount","stamp","flag","note","category","revision"];
    static readonly CultureInfo Invariant=CultureInfo.InvariantCulture;
    public TestContext TestContext { get; set; }=null!;

    [TestMethod,TestCategory("Performance")]
    public async Task FourIndependentSnapshots()
    {
        if(Environment.GetEnvironmentVariable("EVIDENCE_RUN_THREE_MILLION")!="1")
            Assert.Inconclusive("各DBの前後を独立に300万件ずつ取得するメモリ検証です。");
        await StreamSnapshots(Count);
    }

    [TestMethod]
    public Task CheckStreamingFixture()=>StreamSnapshots(1000);

    [TestMethod,TestCategory("Performance")]
    public async Task GeneratedSessionRoundTrip()
    {
        if(!OperatingSystem.IsWindows()||Environment.GetEnvironmentVariable("EVIDENCE_SESSION_ROWS")==null)
            Assert.Inconclusive("生成した行の取得・暗号化・復元・再取得を測定します。");
        var count=int.Parse(Environment.GetEnvironmentVariable("EVIDENCE_SESSION_ROWS")!,Invariant);
        Assert.IsTrue(count is >=10 and <=Count);
        await StreamSnapshots(count,true);
    }

    [TestMethod,TestCategory("Integration"),TestCategory("Performance")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task IsolatedDatabaseRoundTrip()
    {
        var run=Environment.GetEnvironmentVariable("EVIDENCE_3M_ID");
        if(!OperatingSystem.IsWindows()||run==null)
            Assert.Inconclusive("専用の一時 PostgreSQL と LocalDB が必要です。WINDOWS-VERIFICATION.md を参照。");
        // 通常の接続設定を受け付けず、今回の検証用に作成したローカルの接続先だけを使う。
        var database="dbcl3m_"+Guid.ParseExact(run,"N").ToString("N");
        var port=int.Parse(Environment.GetEnvironmentVariable("EVIDENCE_3M_PORT")!,Invariant);
        Assert.IsTrue(port is >=1024 and <=65535);
        var pg=new NpgsqlConnectionStringBuilder {
            Host="127.0.0.1",Port=port,Database=database,Username=database,Pooling=false,
            Password=Environment.GetEnvironmentVariable("EVIDENCE_3M_PASSWORD")??throw new InvalidOperationException()
        }.ConnectionString;
        var sql=new SqlConnectionStringBuilder {
            DataSource=@"(localdb)\"+database,InitialCatalog=database,IntegratedSecurity=true,TrustServerCertificate=true,Pooling=false
        }.ConnectionString;
        var name="capture_"+Guid.NewGuid().ToString("N");
        var path=Path.Combine(Path.GetTempPath(),name+".bin");
        await using var postgresDb=new NpgsqlConnection(pg);
        await using var sqlDb=new SqlConnection(sql);
        await postgresDb.OpenAsync();
        await sqlDb.OpenAsync();
        static async Task Execute(DbConnection db,string query)
        {
            await using var command=db.CreateCommand();
            command.CommandText=query;command.CommandTimeout=600;
            await command.ExecuteNonQueryAsync();
        }
        async Task<(Snapshot Pg,Snapshot Sql)> Capture(TrackedTable target)
        {
            var (p,s)=(target.PgSpec,target.SqlSpec);
            var counts=(await Engine.CountRows(true,pg,p),await Engine.CountRows(false,sql,s));
            Assert.AreEqual(((long)Count,(long)Count),counts);
            return await Engine.CapturePair(pg,sql,p,s,target.PgBefore,target.SqlBefore,counts);
        }
        try {
            await Execute(postgresDb,CapturePerformanceTests.SeedTable(true,name,Count));
            await Execute(sqlDb,CapturePerformanceTests.SeedTable(false,name,Count));
            var common=TableCatalog.Common(await TableCatalog.Read(true,pg),await TableCatalog.Read(false,sql));
            var (p,s)=common.Single(t=>t.Postgres.Name==name).AutomaticSpecs([]);
            p=p with{Definition=await TableCatalog.ReadColumns(true,pg,name)};
            s=s with{Definition=await TableCatalog.ReadColumns(false,sql,name)};
            var target=new TrackedTable(p.WithAutomaticMetadata(s),s.WithAutomaticMetadata(p));
            var before=await Measure("Count and capture before",()=>Capture(target));
            CheckRows(before.Pg,before.Sql,Count,false);
            await Measure("Save",()=>Task.Run(()=>{
                var state=new SavedSession(5,"test",name,"","",[],null,null,null,null,null,[],"","",
                    Targets:[target with{PgBefore=before.Pg,SqlBefore=before.Sql}]);
                SessionStore.Save(path,state);
                return new FileInfo(path).Length;
            }));
            before=default;
            GC.Collect();
            var loaded=await Measure("Load",()=>Task.Run(()=>SessionStore.Load(path)));
            var restored=loaded.Targets!.Single();
            CheckRows(restored.PgBefore!,restored.SqlBefore!,Count,false);
            foreach(var postgres in new[]{true,false}) {
                var table=(postgres?"public.":"dbo.")+name;
                await Execute(postgres?postgresDb:sqlDb,$"""
                    UPDATE {table} SET amount=amount+1 WHERE id=2;
                    UPDATE {table} SET note='{(postgres?"Test":"TEST")}' WHERE id=4;
                    DELETE FROM {table} WHERE id=3000000;
                    INSERT INTO {table} SELECT 3000001,'0003000001',30000.01,stamp,flag,note,1,3000001 FROM {table} WHERE id=1;
                    """);
            }
            var after=await Measure("Count and capture after",()=>Capture(restored));
            CheckRows(after.Pg,after.Sql,Count,true);
            await Measure("Compare and XML",()=>Task.FromResult(CheckWorkbook(
                restored.PgBefore!,after.Pg,restored.SqlBefore!,after.Sql,restored.PgSpec,Count)));
        } finally {
            File.Delete(path);
            try {await Execute(postgresDb,$"DROP TABLE IF EXISTS public.{name}");}
            finally {await Execute(sqlDb,$"DROP TABLE IF EXISTS dbo.{name}");}
        }
    }

    async Task StreamSnapshots(int count,bool restore=false)
    {
        var spec=new TableSpec("public","generated",["id"],[],AutoMatch:true);
        async Task<Snapshot> Read(bool pg,bool after,Snapshot? previous=null)
        {
            using var reader=new GeneratedReader(count,pg,after);
            var (columns,rows)=await Engine.ReadRows(reader,pg,spec,previous,default,null,count);
            return new(columns,rows,DateTimeOffset.UnixEpoch);
        }
        var pb=await Measure("PG before",()=>Read(true,false));
        var sb=await Measure("SQL before",()=>Read(false,false));
        if(restore&&OperatingSystem.IsWindows()) {
            CheckRows(pb,sb,count,false);
            var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".bin");
            Action<string,SavedSession> save=SessionStore.Save;
            Func<string,SavedSession> load=SessionStore.Load;
            try {
                var size=await Measure("Save",()=>{
                    save(path,new(5,"test",spec.Name,"","",[],null,null,null,null,null,[],"","",
                        Targets:[new(spec,spec,pb,sb)]));
                    return Task.FromResult(new FileInfo(path).Length);
                });
                TestContext.WriteLine($"Encrypted session {size} bytes");
                pb=sb=null!;
                GC.Collect();
                var table=await Measure("Load",()=>Task.FromResult(load(path).Targets!.Single()));
                pb=table.PgBefore!;sb=table.SqlBefore!;
            } finally {File.Delete(path);}
        }
        var pa=await Measure("PG after",()=>Read(true,true,restore?pb:null));
        var sa=await Measure("SQL after",()=>Read(false,true,restore?sb:null));
        Assert.AreEqual(restore,ReferenceEquals(pb.Rows["[\"1\"]"],pa.Rows["[\"1\"]"]));
        Assert.AreEqual(restore,ReferenceEquals(sb.Rows["[\"1\"]"],sa.Rows["[\"1\"]"]));
        Assert.AreNotSame(pb.Rows["[\"1\"]"],sb.Rows["[\"1\"]"]);
        await Measure("Compare and XML",()=>Task.FromResult(CheckWorkbook(pb,pa,sb,sa,spec,count)));
        CheckRows(pb,sb,count,false);
        CheckRows(pa,sa,count,true);
    }

    async Task<T> Measure<T>(string stage,Func<Task<T>> action)
    {
        var bytes=GC.GetTotalAllocatedBytes(true);
        var timer=Stopwatch.StartNew();
        var result=await action();
        timer.Stop();
        var allocated=GC.GetTotalAllocatedBytes(true)-bytes;
        using var process=Process.GetCurrentProcess();
        TestContext.WriteLine($"{stage} {timer.Elapsed.TotalSeconds:F4}s, allocated {allocated/1048576d:F2} MiB, peak working set {process.PeakWorkingSet64/1048576d:F1} MiB");
        return result;
    }

    static void CheckRows(Snapshot pg,Snapshot sql,int count,bool after)
    {
        foreach(var snapshot in new[]{pg,sql}) {
            CollectionAssert.AreEqual(Columns,snapshot.Columns);
            Assert.AreEqual(count,snapshot.Rows.Count);
        }
        // 辞書の列挙順や DB 間の一致だけに頼らず、主キーごとに全列を検査。
        for(var i=1;i<=count;i++) {
            var id=after&&i==count?count+1:i;
            var text=id.ToString(Invariant);
            var key="[\""+text+"\"]";
            var row=pg.Rows[key];
            var other=sql.Rows[key];
            if(row.Length!=8||row[0]!=text||row[1]!=id.ToString("D10",Invariant)
                ||row[2]!=(id/100m+(after&&id==2?1:0)).ToString("G29",Invariant)
                ||row[3]!="2026-10-08T01:02:03.1234560"||row[4]!=(id%2==0?"True":"False")
                ||row[5]!=(after&&id==4?"Test":id%3==0?null:"test")
                ||row[6]!=(id%10).ToString(Invariant)||row[7]!=text)
                Assert.Fail("PG "+key);
            if(after&&id==4) {
                var expected=row.ToArray();expected[5]="TEST";
                CollectionAssert.AreEqual(expected,other);
            } else if(!row.AsSpan().SequenceEqual(other))Assert.Fail("SQL "+key);
        }
    }

    static (string Xml,ResultSummary[] Results) CheckWorkbook(Snapshot pb,Snapshot pa,Snapshot sb,Snapshot sa,TableSpec spec,int count)
    {
        using var book=new EvidenceWorkbook();
        book.Add(pb,pa,sb,sa,spec);
        var (xml,results,preview)=book.Finish();
        Assert.AreEqual(4,results.Length);
        foreach(var (id,operation) in new[]{(2,"更新"),(4,"更新"),(count,"削除"),(count+1,"追加")}) {
            var result=results.Single(r=>r.主キー=="[\""+id.ToString(Invariant)+"\"]");
            Assert.AreEqual(operation,result.PG操作);
            Assert.AreEqual(operation,result.SQL操作);
            Assert.AreEqual(id==4?"不一致":"一致",result.判定);
            if(operation=="更新")Assert.AreEqual(id==2?"amount":"note",result.変更列);
        }
        XNamespace ss=EvidenceWorkbook.Namespace;
        var sheet=XDocument.Parse(xml).Root!.Element(ss+"Worksheet")!.Element(ss+"Table")!;
        Assert.IsTrue(sheet.Descendants(ss+"Cell").All(cell=>cell.Attribute(ss+"Formula")==null
            &&(string?)cell.Element(ss+"Data")?.Attribute(ss+"Type")=="String"));
        var restored=Engine.ReadPreview(xml);
        Assert.AreEqual(10,restored.ColumnCount);
        Assert.AreEqual(LargeTableTests.PreviewSignature(preview),LargeTableTests.PreviewSignature(restored));
        var rows=restored.Rows.Where(r=>r.Length==10&&r[0].Value is "PostgreSQL" or "SQL Server").ToArray();
        Assert.AreEqual(16,rows.Length);
        CollectionAssert.AreEqual(new[]{"test","test","Test","TEST"},rows.Where(r=>r[2].Value=="4").Select(r=>r[7].Value).ToArray());
        var amounts=rows.Where(r=>r[2].Value=="2").ToArray();
        CollectionAssert.AreEqual(new[]{"0.02","0.02","1.02","1.02"},amounts.Select(r=>r[4].Value).ToArray());
        Assert.IsTrue(amounts.All(r=>r[3].Value=="0000000002"&&r[4].Color=="#fff2cc"));
        Assert.AreEqual(new PreviewCell("×","#ffc7ce"),restored.Rows[^1][7]);
        return (xml,results);
    }

    // 実DB検証と同じ8列。表全体をテスト用に保持せず、ドライバーと同様に文字列を毎回生成する。
    sealed class GeneratedReader(int count,bool pg,bool after):DbDataReader
    {
        int id;
        static readonly Type[] Types=[typeof(int),typeof(string),typeof(decimal),typeof(DateTime),typeof(bool),typeof(string),typeof(int),typeof(long)];
        public override int FieldCount=>Columns.Length;
        public override string GetName(int i)=>Columns[i];
        public override Type GetFieldType(int i)=>Types[i];
        public override bool Read() {
            id++;
            if(after&&id==count)id++;
            return id<=count+(after?1:0);
        }
        public override bool IsDBNull(int i)=>i==5&&id%3==0;
        public override int GetInt32(int i)=>i==0?id:id%10;
        public override long GetInt64(int i)=>id;
        public override string GetString(int i)=>i==1?id.ToString("D10",Invariant):new string((after&&id==4?pg?"Test":"TEST":"test").AsSpan());
        public override decimal GetDecimal(int i)=>id/100m+(after&&id==2?1:0);
        public override DateTime GetDateTime(int i)=>new DateTime(2026,10,8,1,2,3).AddTicks(1234560);
        public override bool GetBoolean(int i)=>id%2==0;
        public override bool HasRows=>true;
        public override bool IsClosed=>false;
        public override int Depth=>0;
        public override int RecordsAffected=>-1;
        public override bool NextResult()=>false;
        public override object this[int i]=>throw new NotSupportedException();
        public override object this[string name]=>throw new NotSupportedException();
        public override int GetOrdinal(string name)=>throw new NotSupportedException();
        public override string GetDataTypeName(int i)=>throw new NotSupportedException();
        public override object GetValue(int i)=>throw new NotSupportedException();
        public override int GetValues(object[] values)=>throw new NotSupportedException();
        public override IEnumerator GetEnumerator()=>throw new NotSupportedException();
        public override byte GetByte(int i)=>throw new NotSupportedException();
        public override char GetChar(int i)=>throw new NotSupportedException();
        public override short GetInt16(int i)=>throw new NotSupportedException();
        public override float GetFloat(int i)=>throw new NotSupportedException();
        public override double GetDouble(int i)=>throw new NotSupportedException();
        public override Guid GetGuid(int i)=>throw new NotSupportedException();
        public override long GetBytes(int i,long offset,byte[]? buffer,int start,int length)=>throw new NotSupportedException();
        public override long GetChars(int i,long offset,char[]? buffer,int start,int length)=>throw new NotSupportedException();
    }
}
