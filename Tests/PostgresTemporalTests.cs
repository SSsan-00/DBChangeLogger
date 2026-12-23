using DbEvidence;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using System.Globalization;

namespace DbEvidenceTests;

[TestClass]
public sealed class PostgresTemporalTests {
    static readonly DateTime Epoch=new(2000,1,1);
    const long DayMicros=86_400_000_000;
    static long Days(DateTime value)=>(value.Date-Epoch).Days;
    static string Format(long raw,bool date)=>PostgresTemporal.TryDateTime(raw,date,out var value)
        ? Engine.Normalize(value)! : PostgresTemporal.Extended(raw,date);

    [TestMethod]
    public void FiniteExtendedDatesKeepYearEraAndMicroseconds() {
        long upper=Days(DateTime.MaxValue)+1;
        long lower=Days(DateTime.MinValue);
        Assert.AreEqual("10000-01-01T00:00:00.0000000",Format(upper,true));
        Assert.AreEqual("10000-02-29T00:00:00.0000000",Format(upper+59,true));
        Assert.AreEqual("10000-03-01T00:00:00.0000000",Format(upper+60,true));
        Assert.AreEqual("10000-01-01T12:34:56.1234560",Format(upper*DayMicros+45_296_123_456,false));
        Assert.AreEqual("10000-01-01T00:00:00.0000000",Format(upper*DayMicros,false));
        Assert.AreEqual("9999-12-31T23:59:59.9999990",Format(upper*DayMicros-1,false));
        Assert.AreEqual("0001-01-01T00:00:00.0000000",Format(lower,true));
        Assert.AreEqual("0001-12-31T00:00:00.0000000 BC",Format(lower-1,true));
        Assert.AreEqual("0001-12-31T23:59:59.9999990 BC",Format(lower*DayMicros-1,false));
        Assert.AreEqual("1999-12-31T23:59:59.9999990",Format(-1,false));
        Assert.AreEqual(Engine.Normalize(DateTime.MaxValue),Format(int.MaxValue,true));
        Assert.AreEqual(Engine.Normalize(DateTime.MinValue),Format(long.MinValue,false));
        Assert.AreNotEqual(Format(upper,true),Format(int.MaxValue,true));
    }

    [TestMethod]
    public void GregorianCyclesPreserveExtendedDatesAndSubsecondTimes() {
        // 独立した DateTime の暦を400年ずつ平行移動する。紀元前は西暦0年を1 BCと表示。
        var random=new Random(95000);
        foreach(var cycles in new[]{-16,-6,20,21,729}) {
            for(var i=0;i<1000;i++) {
                var date=new DateTime(2000,1,1).AddDays(random.Next(146097));
                var micros=random.NextInt64(DayMicros);
                var year=date.Year+400*cycles;
                var days=Days(date)+146097L*cycles;
                string Expected(DateTime dt)=>(year<=0?1-year:year).ToString("D4",CultureInfo.InvariantCulture)
                    +dt.ToString("-MM-ddTHH:mm:ss.fffffff",CultureInfo.InvariantCulture)+(year<=0?" BC":"");
                Assert.AreEqual(Expected(date),Format(days,true));
                Assert.AreEqual(Expected(date.AddTicks(micros*10)),Format(checked(days*DayMicros+micros),false));
            }
        }
    }

    [TestMethod]
    public void GeneratedRepresentableValuesExactlyMatchLegacyFormatting() {
        var random=new Random(10000);
        for(var i=0;i<20000;i++) {
            var ticks=random.NextInt64(DateTime.MaxValue.Ticks/10+1)*10;
            var dt=new DateTime(ticks);
            Assert.AreEqual(Engine.Normalize(dt),Format((dt.Ticks-Epoch.Ticks)/10,false));
            Assert.AreEqual(Engine.Normalize(dt.Date),Format(Days(dt),true));
            Assert.AreEqual(Engine.Normalize(dt),PostgresTemporal.Extended((dt.Ticks-Epoch.Ticks)/10,false));
        }
    }

    [TestMethod,TestCategory("IsolatedDatabase")]
    public async Task CaptureReadsNinetyFiveThousandIncludingYearTenThousandWithoutLoss() {
        var pg=Environment.GetEnvironmentVariable("DBCL_TEST_PG");
        if(string.IsNullOrEmpty(pg))Assert.Inconclusive("専用の隔離PostgreSQLでのみ実行");
        var name="date_fixture_"+Guid.NewGuid().ToString("N");
        await using var setup=new NpgsqlConnection(pg);await setup.OpenAsync();
        async Task Run(string sql) {await using var cmd=new NpgsqlCommand(sql,setup);cmd.CommandTimeout=120;await cmd.ExecuteNonQueryAsync();}
        bool domain=false,table=false,view=false;
        try {
            await Run($"CREATE DOMAIN public.\"{name}_domain\" AS date");domain=true;
            await Run($"CREATE TABLE public.\"{name}\" (id int primary key,d date,ts timestamp,tz timestamptz,dom public.\"{name}_domain\")");table=true;
            await Run($@"INSERT INTO public.""{name}"" SELECT i,
                CASE WHEN i=24001 THEN date '10000-01-01' WHEN i=24002 THEN date '0001-12-31 BC' WHEN i=24003 THEN date '5874897-12-31' WHEN i=24004 THEN NULL WHEN i=24005 THEN date 'infinity' WHEN i=24006 THEN date '-infinity' ELSE date '2026-12-23' END,
                CASE WHEN i=24001 THEN timestamp '10000-01-01 12:34:56.123456' WHEN i=24002 THEN timestamp '0001-12-31 23:59:59.999999 BC' WHEN i=24003 THEN timestamp '294276-12-31 23:59:59.999999' WHEN i=24004 THEN NULL WHEN i=24005 THEN timestamp 'infinity' WHEN i=24006 THEN timestamp '-infinity' ELSE timestamp '2026-12-23 01:02:03.654321' END,
                CASE WHEN i=24001 THEN timestamptz '10000-01-01 12:34:56.123456+09' WHEN i=24004 THEN NULL WHEN i=24005 THEN timestamptz 'infinity' WHEN i=24006 THEN timestamptz '-infinity' ELSE timestamptz '2026-12-23 10:02:03.654321+09' END,
                CASE WHEN i=24001 THEN date '10000-01-01' WHEN i=24004 THEN NULL WHEN i=24005 THEN date 'infinity' WHEN i=24006 THEN date '-infinity' ELSE date '2026-12-23' END
                FROM generate_series(1,95000) i");
            await Run($"CREATE VIEW public.\"{name}_ordered\" AS SELECT * FROM public.\"{name}\" ORDER BY id");view=true;
            // Verify that Npgsql's original typed read fails on the exact reproduced value.
            await using(var cmd=new NpgsqlCommand("SELECT date '10000-01-01'",setup))
            await using(var r=await cmd.ExecuteReaderAsync()){
                Assert.IsTrue(await r.ReadAsync());
                try{_=await r.GetFieldValueAsync<DateTime>(0);Assert.Fail("The old DateTime reader must reject year 10000.");}
                catch(Exception e) when(e is InvalidCastException or ArgumentOutOfRangeException or OverflowException){}
            }
            var spec=new TableSpec("public",name+"_ordered",["id"],[]);
            var before=await Engine.Capture(true,pg,spec,expectedRows:95000);
            Assert.AreEqual(95000,before.Rows.Count);
            var special=before.Rows["[\"24001\"]"];
            CollectionAssert.AreEqual(new[]{"24001","10000-01-01T00:00:00.0000000","10000-01-01T12:34:56.1234560","10000-01-01T03:34:56.1234560","10000-01-01T00:00:00.0000000"},special);
            Assert.AreEqual("0001-12-31T00:00:00.0000000 BC",before.Rows["[\"24002\"]"][1]);
            Assert.AreEqual("0001-12-31T23:59:59.9999990 BC",before.Rows["[\"24002\"]"][2]);
            Assert.AreEqual("5874897-12-31T00:00:00.0000000",before.Rows["[\"24003\"]"][1]);
            Assert.AreEqual("294276-12-31T23:59:59.9999990",before.Rows["[\"24003\"]"][2]);
            Assert.IsTrue(before.Rows["[\"24004\"]"].Skip(1).All(x=>x is null));
            Assert.IsTrue(before.Rows["[\"24005\"]"].Skip(1).All(x=>x==Engine.Normalize(DateTime.MaxValue)));
            Assert.IsTrue(before.Rows["[\"24006\"]"].Skip(1).All(x=>x==Engine.Normalize(DateTime.MinValue)));
            Assert.AreEqual("2026-12-23T01:02:03.6543210",before.Rows["[\"1\"]"][2]);
            Assert.AreEqual(before.Rows["[\"1\"]"][2],before.Rows["[\"1\"]"][3]);
            await Run($"UPDATE public.\"{name}\" SET d=date '10000-01-02' WHERE id=24001");
            var after=await Engine.Capture(true,pg,spec,before,expectedRows:95000);
            Assert.AreEqual(95000,after.Rows.Count);Assert.AreSame(before.Rows["[\"1\"]"],after.Rows["[\"1\"]"]);
            Assert.AreEqual("10000-01-01T00:00:00.0000000",special[1]);
            Assert.AreEqual("10000-01-02T00:00:00.0000000",after.Rows["[\"24001\"]"][1]);
            Assert.AreSame(special[2],after.Rows["[\"24001\"]"][2]);
            var changes=Engine.Compare(before,after,before,after,spec);
            Assert.AreEqual(1,changes.Count);Assert.IsTrue(changes[0].Match);CollectionAssert.AreEqual(new[]{1},changes[0].Pg.Changed);
            using var book=new EvidenceWorkbook();
            book.Add(before,after,before,after,spec);
            var output=book.Finish();
            System.Xml.Linq.XNamespace ss=EvidenceWorkbook.Namespace;
            var cells=System.Xml.Linq.XDocument.Parse(output.Xml).Descendants(ss+"Data").ToArray();
            Assert.IsTrue(cells.Any(c=>c.Value==special[1]&&(string?)c.Attribute(ss+"Type")=="String"));
            Assert.IsTrue(cells.Any(c=>c.Value==after.Rows["[\"24001\"]"][1]&&(string?)c.Attribute(ss+"Type")=="String"));
            if(OperatingSystem.IsWindows()) {
                var file=Path.Combine(Path.GetTempPath(),name+".bin");
                try {
                    var small=before with{Rows=new(){["[\"24001\"]"]=special}};
                    var state=new SavedSession(5,"fixture",spec.Name,"","",[],null,null,null,null,output.Xml,[],"","",Targets:[new(spec,spec,small,small)]);
                    SessionStore.Save(file,state);
                    var restored=SessionStore.Load(file).Targets!.Single().PgBefore!;
                    CollectionAssert.AreEqual(special,restored.Rows["[\"24001\"]"]);
                } finally {File.Delete(file);}
            }
            Console.WriteLine("95000 rows, extended date/timestamp/timestamptz/domain, NULL, unchanged row reuse and exact diff passed");
        } finally {
            if(view)await Run($"DROP VIEW public.\"{name}_ordered\"");
            if(table)await Run($"DROP TABLE public.\"{name}\"");
            if(domain)await Run($"DROP DOMAIN public.\"{name}_domain\"");
        }
    }
}
