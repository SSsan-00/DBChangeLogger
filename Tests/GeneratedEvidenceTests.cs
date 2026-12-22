using System.Globalization;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using DbEvidence;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DbEvidenceTests;

[TestClass]
public sealed class GeneratedEvidenceTests
{
    static readonly string?[] Values=[null,""," ", "  前後  ","00123","=1+1","+1","-2","@a",
        "\r\n\t","<&>\"'","a]]>b","日本語🍎","〈NULL〉","〈行なし〉","1E10","2026-10-01"];

    // 固定シードと表番号で再現。通常・自動・業務キー・主キーなし、列順違いを混在させる。
    [TestMethod]
    public void GeneratedWorkbooksMatchCombinedXmlSummariesAndEveryPreviewCell()
    {
        // 7808014で採取。XML・TSVのプラットフォーム改行だけをそろえ、共有ロジックの変更も検出する。
        using var corpus=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Include(string value)=>corpus.AppendData(Encoding.UTF8.GetBytes(value.Replace("\r\n","\n")+"\0"));
        for(var seed=0;seed<40;seed++) {
            var random=new Random(seed);
            using var book=new EvidenceWorkbook();
            var tables=new List<string>();
            var expected=new List<ResultSummary>();
            for(var table=0;table<=seed%4;table++) {
                var mode=(seed+table)%4;
                var columns=new[]{"id","code","ignored"}.Concat(Enumerable.Range(0,1+random.Next(7)).Select(i=>"列<&>"+i)).ToArray();
                var spec=new TableSpec("public","T\r\n"+table,mode==3?[]:["id"],["ignored"],
                    Filter:new("code","=", " a\rb\nc "),Columns:table%2==0?columns:null,
                    MatchKeys:mode==2?["code"]:null,ComparisonIgnored:mode==2?["id"]:null,AutoMatch:mode is 1 or 3);
                Snapshot Make(bool reverse) {
                    var rows=new Dictionary<string,string?[]>();
                    foreach(var id in Enumerable.Range(0,8).OrderBy(_=>random.Next())) {
                        if(random.Next(3)==0)continue;
                        string?[] row=[id.ToString(CultureInfo.InvariantCulture),"k"+id,"ignored"+random.Next(2),
                            ..columns.Skip(3).Select(_=>Values[random.Next(Values.Length)])];
                        if(reverse)Array.Reverse(row);
                        rows.Add(mode==3?"row:"+rows.Count:JsonSerializer.Serialize(new[]{id.ToString(CultureInfo.InvariantCulture)}),row);
                    }
                    return new(reverse?columns.Reverse().ToArray():columns,rows,DateTimeOffset.UnixEpoch,mode==3);
                }
                var pb=Make(false);var sb=Make(true);
                var pa=seed%5==0?pb:Make(true);var sa=seed%7==0?sb:Make(false);
                var changes=Engine.Compare(pb,pa,sb,sa,spec);
                var full=Engine.Render(columns,changes,spec,pb,pa,sb,sa);
                Include(JsonSerializer.Serialize(changes));
                Include(full.Html);
                Include(full.Text);
                Include(full.SpreadsheetXml);
                tables.Add(full.SpreadsheetXml);
                foreach(var e in changes)expected.Add(new(e.Key,e.Pg.Operation,e.Sql.Operation,
                    string.Join(", ",e.Pg.Changed.Concat(e.Sql.Changed).Distinct().Select(i=>columns[i])),e.Match?"一致":"不一致",spec.Name));
                book.Add(pb,pa,sb,sa,spec);
            }
            var actual=book.Finish();
            var xml=Engine.CombineSpreadsheetXml(tables);
            Assert.AreEqual(xml,actual.Xml,$"seed {seed}");
            CollectionAssert.AreEqual(expected,actual.Results,$"seed {seed}");
            var preview=Engine.ReadPreview(xml);
            Assert.AreEqual(preview.ColumnCount,actual.Preview.ColumnCount);
            Assert.AreEqual(preview.Rows.Length,actual.Preview.Rows.Length);
            for(var i=0;i<preview.Rows.Length;i++)
                CollectionAssert.AreEqual(preview.Rows[i],actual.Preview.Rows[i],$"seed {seed}, row {i}");
        }
        Assert.AreEqual("B50B2DB1B9CF65A327970DD248F0D3C64E9E0CAFCD30AF80DA877B2C5970D92C",Convert.ToHexString(corpus.GetHashAndReset()));
    }

    // 1キーの前後の有無・操作の全組合せ。期待値はXMLやCompareの戻り値から求めない。
    [TestMethod]
    public void OperationMatrixKeepsMarkersColorsPlaceholdersAndFinalJudgments()
    {
        const string white="#ffffff",yellow="#fff2cc",blue="#ddebf7",gray="#dddddd";
        string[] columns=["id","value","stamp"];
        string[] operations=["変更なし","追加","削除","更新"];
        foreach(var auto in new[]{true,false})
        foreach(var pg in operations)
        foreach(var sql in operations)
        foreach(var differs in new[]{false,true}) {
            var spec=new TableSpec("public","x",["id"],["stamp"],AutoMatch:auto);
            Snapshot State(string op,bool before,bool isSql) {
                var missing=before?op=="追加":op=="削除";
                var value=before&&op=="更新"?(isSql?"旧S":"旧P"):isSql&&differs?"other":"final";
                return new(columns,missing?new():new(){["key"]=["1",value,before?"a":"b"]},DateTimeOffset.UnixEpoch);
            }
            using var book=new EvidenceWorkbook();
            book.Add(State(pg,true,false),State(pg,false,false),State(sql,true,true),State(sql,false,true),spec);
            var (_,results,preview)=book.Finish();
            var none=pg=="変更なし"&&sql=="変更なし";
            var countMismatch=(pg=="変更なし")!=(sql=="変更なし");
            var valueDiff=pg!=sql||differs&&(pg!="削除"||auto)&&!none;
            var context=$"auto={auto}, {pg}/{sql}, differs={differs}";
            Assert.AreEqual(none?8:12,preview.Rows.Length,context);
            Assert.AreEqual("除外列: stamp",preview.Rows[1].Single().Value,context);
            Assert.AreEqual(none?0:1,results.Length,context);
            if(!none) {
                Assert.AreEqual(valueDiff?"不一致":"一致",results[0].判定,context);
                foreach(var (op,offset,db) in new[]{(pg,0,"PostgreSQL"),(sql,1,"SQL Server")})
                foreach(var before in new[]{true,false}) {
                    var row=preview.Rows[(before?4:9)+offset];
                    var color=op=="追加"?blue:op=="削除"?gray:white;
                    Assert.AreEqual(new PreviewCell(db,white),row[0],context);
                    Assert.AreEqual(new PreviewCell(op,color),row[1],context);
                    var state=State(op,before,offset==1).Rows.Values.SingleOrDefault();
                    for(var i=0;i<columns.Length;i++) {
                        var value=op=="変更なし"?"":state==null?"〈行なし〉":state[i]!;
                        Assert.AreEqual(new PreviewCell(value,op=="更新"&&i==1?yellow:color),row[i+2],context);
                    }
                }
            }
            var marks=new[]{pg!=sql?"×":"◯",valueDiff?"×":"◯",countMismatch?"×":"除外"};
            CollectionAssert.AreEqual(marks.Select(m=>new PreviewCell(m,m=="×"?"#ffc7ce":m=="◯"?"#e2f0d9":white)).ToArray(),
                preview.Rows[^1][2..],context);
        }
    }

    [TestMethod]
    public void MultiRowUpdatesKeepBothBlocksAndJudgeRawValuesAcrossAllRows()
    {
        // 同じ表示になる異なる値。各位置に1件だけ差を置き、末尾以外の差も判定に残す。
        (string? Raw,string Display)[] pairs=[(null,"〈NULL〉"),("","〈空文字〉"),("\n",@"\n"),("\t",@"\t")];
        foreach(var auto in new[]{false,true})
        for(var pg=0;pg<=4;pg++)
        for(var sql=0;sql<=4;sql++)
        for(var mismatch=-1;mismatch<Math.Min(pg,sql);mismatch++) {
            var context=$"auto={auto}, pg={pg}, sql={sql}, mismatch={mismatch}";
            var spec=new TableSpec("public","updates",["id"],["stamp"],AutoMatch:auto);
            Snapshot State(int count,bool after,bool isSql) {
                var rows=new Dictionary<string,string?[]>();
                foreach(var i in Enumerable.Range(0,count).Reverse()) {
                    var id=i.ToString(CultureInfo.InvariantCulture);
                    var value=isSql&&i==mismatch?pairs[i].Display:pairs[i].Raw;
                    rows.Add(id,[id,"L"+id,after?value:"old",isSql?"S":"P"]);
                }
                return new(["id","line","value","stamp"],rows,DateTimeOffset.UnixEpoch);
            }
            using var book=new EvidenceWorkbook();
            book.Add(State(pg,false,false),State(pg,true,false),State(sql,false,true),State(sql,true,true),spec);
            var (xml,results,preview)=book.Finish();
            var n=Math.Max(pg,sql);
            Assert.AreEqual(n,results.Length,context);
            for(var i=0;i<n;i++)
                Assert.AreEqual(pg!=sql||i==mismatch?"不一致":"一致",results[i].判定,context);

            var labels=auto&&n>1?3:2;
            var data=n==0?0:Math.Max(1,pg)+Math.Max(1,sql);
            foreach(var rows in new[]{preview.Rows,Engine.ReadPreview(xml).Rows}) {
                Assert.AreEqual(labels+6+2*data,rows.Length,context);
                Assert.AreEqual(0,rows[labels+2+data].Length,context);
                foreach(var after in new[]{false,true}) {
                    var start=labels+(after?data+3:0);
                    Assert.AreEqual(after?"操作後":"操作前",rows[start].Single().Value,context);
                    var index=start+2;
                    foreach(var (db,count) in new[]{("PostgreSQL",pg),("SQL Server",sql)}) {
                        if(n>0&&count==0)
                            CollectionAssert.AreEqual(new[]{db,"変更なし","","","",""},rows[index++].Select(c=>c.Value).ToArray(),context);
                        for(var i=0;i<count;i++) {
                            var row=rows[index++];
                            Assert.AreEqual(db,row[0].Value,context);
                            Assert.AreEqual("更新",row[1].Value,context);
                            Assert.AreEqual("L"+i,row[3].Value,context);
                            Assert.AreEqual(new PreviewCell(after?pairs[i].Display:"old","#fff2cc"),row[4],context);
                        }
                    }
                }
                var marks=pg!=sql?new[]{"×","×","×","×"}:new[]{"◯","◯",mismatch<0?"◯":"×","除外"};
                CollectionAssert.AreEqual(marks,rows[^1].Skip(2).Select(c=>c.Value).ToArray(),context);
            }
        }
    }

    // 702afcf / 812dfb4。小表では頻度辞書の代わりに1件ずつ相殺し、分離できる行対を直接探す。
    [TestMethod]
    public void AutomaticSortMatchesMultisetRankingAndPairSeparation()
    {
        string[] columns=["id","a","b","c","d","e","state","skip"];
        string?[] values=[null,null,"","A","a","é","e\u0301","I","ı","0","00"];
        var spec=new TableSpec("public","rank",["id"],["skip"],ComparisonIgnored:["e"],AutoMatch:true);
        var active=Enumerable.Range(0,7).ToArray();
        for(var seed=0;seed<256;seed++) {
            var random=new Random(seed);
            (Snapshot Before,Snapshot After,Change[] Changes) Make(int count) {
                var before=new Snapshot(columns,new(),DateTimeOffset.UnixEpoch);
                var after=before with{Rows=new()};
                var changes=new List<Change>();
                foreach(var n in Enumerable.Range(0,count+1).OrderBy(_=>random.Next())) {
                    var key=n.ToString(CultureInfo.InvariantCulture);
                    string?[] row=[key,null,null,null,null,null,"new","x"];
                    for(var i=1;i<=5;i++)row[i]=values[random.Next(1+(seed+i)%values.Length)];
                    var old=row.ToArray();old[7]="ignored";
                    if(n==count){before.Rows.Add(key,old);after.Rows.Add(key,row);continue;}
                    var op=seed%3==0?"更新":new[]{"追加","削除","更新"}[random.Next(3)];
                    if(op=="更新"){old[6]="old";if(seed%2==1)old[random.Next(1,6)]="old";}
                    if(op!="追加")before.Rows.Add(key,old);
                    if(op!="削除")after.Rows.Add(key,row);
                    changes.Add(new(key,op,op=="追加"?null:old,op=="削除"?null:row,[]));
                }
                return (before,after,changes.ToArray());
            }
            var pg=Make(seed%12);var sql=Make(seed%4==0?seed%12:seed/12%11);
            var both=pg.Changes.Concat(sql.Changes).ToArray();
            static string? Value(Change c,int i)=>(c.After??c.Before!)[i];
            (bool,int,int,int,int,int) Score(int i) {
                var p=pg.Changes.Select(c=>Value(c,i)).OfType<string>().ToList();
                var s=sql.Changes.Select(c=>Value(c,i)).OfType<string>().ToList();
                var remaining=s.ToList();
                var unchanged=both.Count(c=>c.Operation=="更新"&&c.Before![i]==c.After![i]);
                return (i!=0&&i!=5,unchanged,p.Count(remaining.Remove),p.Count+s.Count,
                        p.Distinct().Count()+s.Distinct().Count(),-i);
            }
            var keys=new List<int>();
            bool Splits(Change[] rows,int i)=>rows.Any(x=>rows.Any(y=>
                Value(x,i)!=Value(y,i)&&keys.All(k=>Value(x,k)==Value(y,k))));
            foreach(var i in active.OrderByDescending(Score))
                if(keys.Count<3&&(Splits(pg.Changes,i)||Splits(sql.Changes,i)))keys.Add(i);

            // 先頭の有効列 id は各DB内で一意。操作種別まで同点でも全列比較の先頭で決まる。
            string[] Order(Change[] rows) {
                var sorted=rows.OrderBy(_=>0);
                foreach(var k in keys)sorted=sorted.ThenBy(c=>Value(c,k),StringComparer.Ordinal);
                return sorted.ThenBy(c=>c.Operation,StringComparer.Ordinal).ThenBy(c=>c.Key,StringComparer.Ordinal)
                    .Select(c=>c.Key).ToArray();
            }
            var actual=Engine.Compare(pg.Before,pg.After,sql.Before,sql.After,spec);
            var label=$"seed={seed}";
            Assert.AreEqual(Math.Max(pg.Changes.Length,sql.Changes.Length),actual.Count,label);
            var names=keys.Select(i=>columns[i]).ToArray();
            foreach(var item in actual)CollectionAssert.AreEqual(names,item.SortColumns!,label);
            CollectionAssert.AreEqual(Order(pg.Changes),actual.Select(e=>e.Pg.Key).Where(k=>k!="").ToArray(),label);
            CollectionAssert.AreEqual(Order(sql.Changes),actual.Select(e=>e.Sql.Key).Where(k=>k!="").ToArray(),label);
            if(pg.Changes.Length!=sql.Changes.Length)Assert.IsTrue(actual.All(e=>!e.Match),label);
        }
    }

    [TestMethod]
    public void AutomaticOrderUsesNumericValuesAndJudgesExcludedSortCandidates()
    {
        string[] columns=["id","line","stamp","value"];
        var spec=new TableSpec("public","x",["id"],[],AutoMatch:true,
            Definition:[new("id","Int32","integer"),new("line","Int32","integer"),new("stamp","DateTime","timestamp"),new("value","String","text")]);
        for(var n=1;n<=24;n++) {
            var random=new Random(4321+n);
            Snapshot Make(bool sql,bool before) {
                var rows=new Dictionary<string,string?[]>();
                foreach(var i in Enumerable.Range(1,n).OrderBy(_=>random.Next())) {
                    var id=(i+(sql?100:0)).ToString(CultureInfo.InvariantCulture);
                    rows.Add(id,[id,i.ToString(CultureInfo.InvariantCulture),sql?"2026-10-01":"2026-10-02",before?"old":"new"]);
                }
                return new(columns,rows,DateTimeOffset.UnixEpoch);
            }
            var changes=Engine.Compare(Make(false,true),Make(false,false),Make(true,true),Make(true,false),spec);
            Assert.AreEqual(n,changes.Count);
            CollectionAssert.AreEqual(n==1?Array.Empty<string>():new[]{"line"},changes[0].SortColumns!);
            for(var i=0;i<n;i++) {
                var e=changes[i];
                Assert.AreEqual((i+1).ToString(CultureInfo.InvariantCulture),e.Pg.After![1]);
                Assert.AreEqual(e.Pg.After[1],e.Sql.After![1]);
                CollectionAssert.AreEqual(new[]{0,2},e.Different);
                Assert.IsFalse(e.Match);
            }
        }
    }

    [TestMethod]
    public void KeylessMultisetsCancelCopiesAndRejectConflictingIdentities()
    {
        var spec=new TableSpec("public","heap",[],["stamp"],AutoMatch:true);
        Snapshot Heap(IEnumerable<string?[]> rows)=>new(["x","y","stamp"],
            rows.Select((row,i)=>(row,i)).ToDictionary(x=>"row:"+x.i,x=>x.row),DateTimeOffset.UnixEpoch,true);
        foreach(var n in Enumerable.Range(2,12)) {
            var before=Heap(Enumerable.Range(0,n).Select(i=>new string?[]{"a"+i,"b"+i,"old"}));
            var after=Heap(Enumerable.Range(0,n).Reverse().Select(i=>new string?[]{"a"+i,"b"+((i+1)%n),"new"}));
            using var book=new EvidenceWorkbook();
            book.Add(before,after,before,after,spec);
            var output=book.Finish();
            Assert.AreEqual(n,output.Results.Length);
            var unknown=output.Preview.Rows.Where(r=>r.Length==5&&r[2].Value=="〈対応不明〉").ToArray();
            Assert.AreEqual(2*n,unknown.Length);
            Assert.IsTrue(unknown.All(r=>r[1].Value=="更新"&&r[3]==new PreviewCell("〈対応不明〉","#fff2cc")));
            foreach(var m in Enumerable.Range(0,14)) {
                var a=Heap(Enumerable.Repeat(new string?[]{null,"","old"},n));
                var b=Heap(Enumerable.Repeat(new string?[]{null,"","new"},m));
                var changes=Engine.Compare(a,b,a,b,spec);
                Assert.AreEqual(Math.Abs(m-n),changes.Count);
                Assert.IsTrue(changes.All(e=>e.Match&&e.Pg.Operation==(m>n?"追加":"削除")));
            }
        }
    }

    // 01dcbd7・00f5332。識別列の推定を止め、重複の相殺と前値不明の表示を独立に調べる。
    [TestMethod]
    public void KeylessResidualCopiesKeepTheirKeysValuesAndMultiplicity()
    {
        var spec=new TableSpec("public","heap",[],["stamp"],AutoMatch:true,AutoMatchExcluded:["x","y"]);
        (string? X,string? Y)[] pool=[(null,""),("",null),("",""),("〈NULL〉",""),
            ("a|b","c"),("a","b|c"),("A","b|c"),("a",null)];
        for(int seed=0;seed<256;seed++) {
            var random=new Random(seed);
            (Snapshot Snapshot,List<(string Key,string?[] Row)> Rows) Make(string side,int count,int[] order) {
                string[] names=["x","y","stamp"];
                var snapshot=new Snapshot(order.Select(i=>names[i]).ToArray(),new(),DateTimeOffset.UnixEpoch,true);
                var rows=new List<(string,string?[])>();
                for(int i=0;i<count;i++) {
                    var (x,y)=pool[random.Next(pool.Length)];
                    var key="row:"+i;
                    string?[] row=[x,y,side+i];
                    rows.Add((key,row));
                    snapshot.Rows.Add(key,order.Select(j=>row[j]).ToArray());
                }
                return (snapshot,rows);
            }
            var pb=Make("pb",seed%23,[0,1,2]);
            var pa=Make("pa",random.Next(24),[2,0,1]);
            var sb=Make("sb",random.Next(24),[1,2,0]);
            var sa=Make("sa",seed%17,[1,0,2]);
            var result=Engine.Compare(pb.Snapshot,pa.Snapshot,sb.Snapshot,sa.Snapshot,spec);
            int Check(string side,List<(string Key,string?[] Row)> left,List<(string Key,string?[] Row)> right,IEnumerable<Change> actual) {
                // 前の末尾から1件ずつ消すと、残るのは各値の先頭側のコピー。
                var extra=new List<(string Key,string?[] Row)>();
                foreach(var item in right) {
                    var index=left.FindLastIndex(b=>b.Row[0]==item.Row[0]&&b.Row[1]==item.Row[1]);
                    if(index<0)extra.Add(item);
                    else left.RemoveAt(index);
                }
                var updates=Math.Min(left.Count,extra.Count);
                var expected=extra.Select((a,i)=>new Change("after:"+a.Key,i<updates?"更新":"追加",null,a.Row,[0,1],updates>0))
                    .Concat(left.Skip(updates).Select(b=>new Change("before:"+b.Key,"削除",b.Row,null,[0,1],updates>0)));
                // 最終ソートは別の検査。キーで正規化し、重複・除外列の値・Changed・Uncertainも比較。
                string Canonical(IEnumerable<Change> rows)=>JsonSerializer.Serialize(rows.OrderBy(c=>c.Key,StringComparer.Ordinal));
                Assert.AreEqual(Canonical(expected),Canonical(actual.Where(c=>c.Operation!="変更なし")),$"seed={seed} {side}");
                return Math.Max(left.Count,extra.Count);
            }
            int pg=Check("PG",pb.Rows,pa.Rows,result.Select(e=>e.Pg));
            int sql=Check("SQL",sb.Rows,sa.Rows,result.Select(e=>e.Sql));
            Assert.AreEqual(Math.Max(pg,sql),result.Count,$"seed={seed}");
            if(pg!=sql)Assert.IsTrue(result.All(e=>!e.Match&&e.Different.SequenceEqual(new[]{0,1})),$"seed={seed}");
        }
    }

    [TestMethod]
    public void KeylessConflictingColumnsRequireAStrictlyBetterCandidate()
    {
        var spec=new TableSpec("public","heap",[],[],AutoMatch:true);
        Snapshot Make(string?[] a,string?[] b)=>new(["x","y","z","id"],new(){["a"]=a,["b"]=b},DateTimeOffset.UnixEpoch,true);
        var before=Make(["x","y","z","1"],[null,null,null,"2"]);
        var after=Make(["x",null,"z","2"],[null,"y",null,"1"]);
        // x と y は1件ずつで食い違う。z が x と同じ対応を再提案しても同点のまま。
        var tied=Engine.Compare(before,after,before,after,spec with{AutoMatchExcluded=["id"]});
        Assert.AreEqual(2,tied.Count);
        Assert.IsTrue(tied.All(e=>e.Pg.Uncertain&&e.Pg.Before==null));
        var resolved=Engine.Compare(before,after,before,after,spec);
        Assert.AreEqual(2,resolved.Count);
        Assert.IsTrue(resolved.All(e=>e.Match&&e.Pg.Before!=null&&e.Pg.After!=null&&e.Pg.Before[3]==e.Pg.After[3]));
        Assert.ThrowsExactly<OperationCanceledException>(()=>Engine.Compare(before,after,before,after,spec,new CancellationToken(true)));
    }

    [TestMethod]
    public void SavedPreviewKeepsRowBoundariesAndStyleAtEachCell()
    {
        const string ns="urn:schemas-microsoft-com:office:spreadsheet";
        foreach(var prefix in new[]{"","s:"})
        foreach(var width in new[]{1,5,300}) {
            string Style(string color)=>$"<Style s:ID='a'><Interior s:Color='{color}'/></Style>";
            var cell=$"<{prefix}Cell s:StyleID='a'><{prefix}Data xml:space='preserve'>  🍎e\u0301&amp;\r\n\t</{prefix}Data></{prefix}Cell>";
            var xml=$"<Workbook xmlns='{ns}' xmlns:s='{ns}' xmlns:f='urn:other'>"+
                Style("#112233")+"<Worksheet><Table><Row>"+string.Concat(Enumerable.Repeat(cell,width))+"</Row>"+
                "<Row/><Row></Row></Table></Worksheet>"+Style("#abcdef")+
                "<Worksheet><Table><f:Row/><Row><Cell s:StyleID='a'/><f:Cell/>"+
                "<Cell f:StyleID='a'><Data xml:space='preserve'> \t </Data></Cell>"+
                "<Cell s:StyleID='unknown'><Data/></Cell></Row></Table></Worksheet></Workbook>";
            var p=Engine.ReadPreview(xml);
            var context=$"prefix={prefix}, width={width}";
            Assert.AreEqual(Math.Max(width,3),p.ColumnCount,context);
            CollectionAssert.AreEqual(new[]{width,0,0,3},p.Rows.Select(r=>r.Length).ToArray(),context);
            foreach(var c in p.Rows[0])Assert.AreEqual(new PreviewCell("  🍎e\u0301&\n\t","#112233"),c,context);
            CollectionAssert.AreEqual(new PreviewCell[]{new("","#abcdef"),new(" \t ","#ffffff"),new("","#ffffff")},p.Rows[3],context);
        }
    }

    [TestMethod]
    public void PreviewSignatureDetectsInteriorEditsOrderAndEmptyRows()
    {
        var d=DemoEvidence.Create();
        var changes=Engine.Compare(d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,d.Spec);
        var xml=Engine.Render(d.PgBefore.Columns,changes,d.Spec,d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,true).SpreadsheetXml;
        var original=Engine.ReadPreview(xml);
        var signature=LargeTableTests.PreviewSignature(original);
        foreach(Action<PreviewCell[][]> edit in new Action<PreviewCell[][]>[] {
            rows=>rows[5][4]=rows[5][4] with{Color="#112233"},
            rows=>rows[5][4]=rows[5][4] with{Value="mutated"},
            rows=>(rows[5],rows[6])=(rows[6],rows[5]),
            rows=>rows[Array.FindIndex(rows,r=>r.Length==0)]=[new("","#ffffff")]
        }) {
            var copy=Engine.ReadPreview(xml);
            edit(copy.Rows);
            Assert.AreNotEqual(signature,LargeTableTests.PreviewSignature(copy));
        }
    }

    [TestMethod]
    public void WorkbookRejectsInvalidTextAndHonorsCancellation()
    {
        var d=DemoEvidence.CreateSingleUpdate();
        var cancelled=new CancellationToken(true);
        using var book=new EvidenceWorkbook();
        Assert.ThrowsExactly<OperationCanceledException>(()=>book.Add(d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,d.Spec,cancelled));
        book.Add(d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,d.Spec);
        Assert.ThrowsExactly<OperationCanceledException>(()=>book.Finish(cancelled));
        using var invalid=new EvidenceWorkbook();
        Assert.ThrowsExactly<ArgumentException>(()=>invalid.Add(d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,d.Spec with{Name="bad\0text"}));
    }

    [TestMethod]
    public void ExcelLimitsApplyToVisibleTextAndIncludeBothMetadataColumns()
    {
        var spec=new TableSpec("public","edge",["id"],[]);
        var empty=new Snapshot(["id","value"],new(),DateTimeOffset.UnixEpoch);
        foreach(var (raw,visible) in new[]{("\t",@"\t"),("\r\n",@"\r\n"),("😀","😀"),("<&","<&")})
        foreach(var length in new[]{32767,32768}) {
            var prefix=new string('9',length-visible.Length);
            var row=empty with{Rows=new(){["1"]=["1",prefix+raw]}};
            foreach(var (before,after) in new[]{(row,empty),(empty,row)}) {
                using var book=new EvidenceWorkbook();
                void Add()=>book.Add(before,after,before,after,spec);
                if(length>32767) {
                    Assert.AreEqual(Engine.ExcelLimitError,Assert.ThrowsExactly<InvalidOperationException>(Add).Message);
                    continue;
                }
                Add();
                var (xml,_,preview)=book.Finish();
                foreach(var result in new[]{preview,Engine.ReadPreview(xml)})
                    Assert.AreEqual(2,result.Rows.Count(r=>r.Length==4&&r[3].Value==prefix+visible));
            }
        }
        foreach(var width in new[]{16382,16383}) {
            var columns=Enumerable.Range(1,width).Select(i=>"c"+i).ToArray();
            string Render()=>Engine.Render(columns,[],spec,empty,empty,empty,empty,true).SpreadsheetXml;
            if(width==16382)Assert.AreEqual(16384,Engine.ReadPreview(Render()).ColumnCount);
            else Assert.AreEqual(Engine.ExcelLimitError,Assert.ThrowsExactly<InvalidOperationException>(()=>Render()).Message);
        }
    }

    [TestMethod]
    public void WorkbookCountsPriorRowsAndSeparatorBeforeWritingTheNextTable()
    {
        var d=DemoEvidence.CreateSingleUpdate();
        using var book=new EvidenceWorkbook();
        book.Add(d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,d.Spec);
        var change=Engine.Compare(d.PgBefore,d.PgAfter,d.SqlBefore,d.SqlAfter,d.Spec).Single();
        var repeated=Enumerable.Repeat(change,262139).ToList();
        // 11 + 1 + (7 + 1) + 4 * 262139 = 1048576。描画直前のキャンセルで巨大なXMLを作らない。
        void Append(TableSpec spec)=>book.Render(d.PgBefore.Columns,repeated,spec,new CancellationToken(true));
        var fits=d.Spec with{Columns=d.PgBefore.Columns};
        Assert.ThrowsExactly<OperationCanceledException>(()=>Append(fits));
        var error=Assert.ThrowsExactly<InvalidOperationException>(()=>Append(fits with{Ignored=["amount"]}));
        Assert.AreEqual(Engine.ExcelLimitError,error.Message);
    }
}
