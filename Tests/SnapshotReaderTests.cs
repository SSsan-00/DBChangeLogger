using System.Data;
using System.Text.Json;
using DbEvidence;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DbEvidenceTests;

[TestClass]
public class SnapshotReaderTests
{
    static readonly TableSpec spec=new("public","generated",["ID"],[],AutoMatch:true);
    static async Task<Snapshot> Read(DataTable table,Snapshot? previous=null,TableSpec? settings=null,
        CancellationToken token=default,IProgress<int>? progress=null,long expectedRows=1)
    {
        using var reader=table.CreateDataReader();
        var (columns,rows)=await Engine.ReadRows(reader,true,settings??spec,previous,token,progress,expectedRows);
        return new(columns,rows,DateTimeOffset.UtcNow,(settings??spec).Keys.Length==0);
    }

    [TestMethod]
    public async Task BatchesKeepReuseProgressAndDuplicateDetectionAcrossBoundaries()
    {
        DataTable Table(params int[] ids) { var t=new DataTable();t.Columns.Add("id",typeof(int));foreach(var id in ids)t.Rows.Add(id);return t; }
        var before=await Read(Table(1,2,3,4));
        using var first=Table(1,2).CreateDataReader();
        var remaining=new Queue<DataTable>([Table(3,4),Table()]);var progress=new List<int>();
        var (columns,rows)=await Engine.ReadRows(first,true,spec,before,default,new InlineProgress(progress.Add),1,null,
            async current=>{await current.DisposeAsync();return remaining.Dequeue().CreateDataReader();},2);
        Assert.AreEqual(4,rows.Count);Assert.AreSame(before.Rows["[\"3\"]"],rows["[\"3\"]"]);CollectionAssert.AreEqual(new[]{4},progress);
        using var duplicate=Table(1,2).CreateDataReader();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(()=>Engine.ReadRows(duplicate,true,spec,null,default,null,0,null,
            async current=>{await current.DisposeAsync();return Table(3,1).CreateDataReader();},2));
    }
    sealed class InlineProgress(Action<int> action):IProgress<int> { public void Report(int value)=>action(value); }

    [TestMethod]
    public async Task GeneratedRowsPreserveCanonicalValuesAndKeysAcrossReordering()
    {
        var table=new DataTable();
        foreach(var (name,type) in new[]{("id",typeof(int)),("amount",typeof(decimal)),("time",typeof(DateTime)),
            ("revision",typeof(long)),("label",typeof(string)),("data",typeof(byte[]))})table.Columns.Add(name,type);
        var random=new Random(713);
        string?[] labels=[null,"","NULL","a","A","日本語\r\n\"\\","😀"];
        for(var i=0;i<2048;i++)
            table.Rows.Add(i,random.NextInt64()/100m,new DateTime(2026,1,1).AddTicks(i/3),long.MinValue+i,
                labels[i%labels.Length],new byte[]{(byte)i,255});
        var before=await Read(table);
        var next=table.Copy();
        next.Rows[1][1]=decimal.MinValue;
        next.Rows[2][2]=DateTime.MaxValue;
        next.Rows[3][4]="A";
        next.Rows[4][4]=DBNull.Value;
        next.Rows[5][3]=long.MaxValue;
        next.Rows.RemoveAt(1000);
        next.ImportRow(table.Rows[1000]);
        next.Rows.Add(-1,0.00m,DateTime.MinValue,0L,"",DBNull.Value);
        var after=await Read(next,before);
        Assert.AreEqual(next.Rows.Count,after.Rows.Count);
        foreach(DataRow r in next.Rows) {
            var values=r.ItemArray.Select(v=>Engine.Normalize(v!)).ToArray();
            var key=JsonSerializer.Serialize(new[]{values[0]});
            CollectionAssert.AreEqual(values,after.Rows[key]);
            if(before.Rows.TryGetValue(key,out var old)&&values.SequenceEqual(old))Assert.AreSame(old,after.Rows[key]);
        }
        Assert.AreEqual("a",before.Rows["[\"3\"]"][4]);
        Assert.AreEqual(6,Engine.Compare(before,after,before,after,spec).Count);
    }

    [TestMethod]
    public async Task GeneratedKeysMatchJsonEvenWithStaleOrReorderedBaselines()
    {
        string[] ids=["","0","00","01","1","10","-1","+1","１２","1\n","1\0","\\","\"","<","&","A","a","😀",
            "a,b","b,c",new string('9',256)];
        foreach(var keys in new string[][] {["id"],["id","part"],["part","id"]}) {
            var settings=spec with{Keys=keys};
            var table=new DataTable();
            table.Columns.Add("id");table.Columns.Add("part");
            foreach(var id in ids)
                foreach(var part in keys.Length==1?new[]{"x"}:ids)table.Rows.Add(id,part);
            var previous=await Read(table,settings:settings);
            var stale=previous with{Rows=previous.Rows.ToDictionary(p=>"!"+p.Key[1..],p=>p.Value)};
            foreach(var baseline in new[]{previous,stale}) {
                var actual=await Read(table,baseline,settings);
                Assert.AreEqual(table.Rows.Count,actual.Rows.Count);
                foreach(DataRow r in table.Rows) {
                    var key=JsonSerializer.Serialize(keys.Select(k=>(string)r[k]).ToArray());
                    CollectionAssert.AreEqual(r.ItemArray,actual.Rows[key],key);
                }
                table.ImportRow(table.Rows[0]);
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(()=>Read(table,baseline,settings));
                table.Rows.RemoveAt(table.Rows.Count-1);
            }
            var reverse=table.Clone();
            foreach(var row in table.Rows.Cast<DataRow>().Reverse())reverse.ImportRow(row);
            var reordered=await Read(reverse,previous,settings);
            foreach(var (key,row) in previous.Rows)Assert.AreSame(row,reordered.Rows[key]);
        }
    }

    [TestMethod]
    public async Task CountHintsAndRepeatedStringsPreserveExactValues()
    {
        var table=new DataTable();
        table.Columns.Add("id",typeof(int));table.Columns.Add("label");
        string?[] labels=["日本語😀",null,new string("日本語😀".AsSpan()),"","0","00","a","A","é","e\u0301","a\0b"];
        int[] ids=[0,1,255,256,-1,int.MinValue,int.MaxValue,42,43,44,45];
        for(var i=0;i<ids.Length;i++)table.Rows.Add(ids[i],labels[i]);
        var before=await Read(table,expectedRows:3_000_000);
        Assert.AreEqual(ids.Length,before.Rows.Count);
        Assert.AreSame(before.Rows["[\"0\"]"][1],before.Rows["[\"255\"]"][1]);
        table.Rows[7][1]="a";
        var after=await Read(table,before,expectedRows:long.MaxValue);
        Assert.AreEqual(ids.Length,after.Rows.Count);
        for(var i=0;i<ids.Length;i++) {
            var key=JsonSerializer.Serialize(new[]{Engine.Normalize(ids[i])});
            Assert.AreEqual(labels[i],before.Rows[key][1]);
            Assert.AreEqual(i==7?"a":labels[i],after.Rows[key][1]);
        }
        Assert.AreEqual("[\"42\"]",Engine.Compare(before,after,before,after,spec).Single().Key);
    }

    [TestMethod]
    public async Task ReusedRowsStillDetectDuplicatesNullsAndCaseDifferences()
    {
        var table=new DataTable();
        table.Columns.Add("id");table.Columns.Add("code");
        table.Rows.Add("x","a");table.Rows.Add("X","A");table.Rows.Add("y","");
        var match=spec with{MatchKeys=["code"]};
        var before=await Read(table,settings:match);
        table.Rows[2][1]="a";
        await Assert.ThrowsExactlyAsync<ComparisonConfigurationException>(()=>Read(table,before,match));
        table.Rows[2][1]=DBNull.Value;
        await Assert.ThrowsExactlyAsync<ComparisonConfigurationException>(()=>Read(table,before,match));
        table.Rows[2][0]=DBNull.Value;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(()=>Read(table,before));
        table.Rows.RemoveAt(2);
        table.ImportRow(table.Rows[0]);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(()=>Read(table,before));
        var keyless=spec with{Keys=[]};
        var rows=await Read(table,settings:keyless);
        Assert.AreEqual(3,rows.Rows.Count);
        Assert.AreNotSame(rows.Rows["row:0"],rows.Rows["row:2"]);
    }

    [TestMethod]
    public async Task ProgressCanCancelDuringReuseWithLowCountHint()
    {
        var table=new DataTable();table.Columns.Add("id",typeof(int));
        for(var i=0;i<10001;i++)table.Rows.Add(i);
        var before=await Read(table);
        using var source=new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(()=>Read(table,before,token:source.Token,progress:new Stop(source)));
        Assert.AreEqual(10001,before.Rows.Count);
    }

    sealed class Stop(CancellationTokenSource source):IProgress<int>
    {
        public void Report(int count){Assert.AreEqual(10000,count);source.Cancel();}
    }
}
