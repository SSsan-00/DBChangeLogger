# 主キーなしの比較を再測定する

[監査結果](QUALITY-AUDIT.md) の A は 8f358bb、B は作業ツリー。Windows x64、PowerShell 7、SDK 9.0.313、.NET 9.0.15、論理CPU 4。6列、stamp は変更検出から除外。後は逆順。copies は40種類に重複させ、PG 20件・SQL 7件を取り除く。copies と sparse は500件ごとに更新。reordered は全行更新、PG後・SQL前の列を反転。insert は前が空。

各版を別 AssemblyLoadContext で実行。並列閾値未満で `Engine.Compare` 全体の時間と呼出スレッドの累積割当を計測。入力生成、強制GC、全出力のJSON化と文字列の完全一致検査は計測外。各2回の暖機を含め、版間・反復間の差があれば停止する。出力順は条件、組番号、版、ms、バイト、結果件数。

直接列挙版の2回分（ms、各行は組番号順）。同じビルドで末尾の dotnet コマンドをもう一度実行。監査表は2回を合わせた中央値。

```text
run 1
copies A 23.210 33.416 53.004 72.665 68.574 77.395 83.653 49.159
copies B 21.249 24.180 69.346 130.931 89.115 76.433 76.719 59.796
sparse A 67.858 99.709 79.362 58.505 65.878 32.036 25.978 29.768
sparse B 55.504 65.443 56.498 102.303 60.420 65.863 25.339 34.570
reordered A 44.870 46.224 43.384 50.163 67.520 72.163 45.419 102.737
reordered B 36.537 34.331 70.883 42.362 58.331 80.822 60.396 66.341
insert A 30.090 22.951 18.895 20.362 22.841 17.531 17.627 18.927
insert B 13.365 16.480 19.402 24.226 16.224 8.312 15.565 11.244

run 2
copies A 100.426 71.474 63.882 71.186 80.010 84.939 103.858 53.794
copies B 84.060 62.134 387.507 109.677 80.875 110.518 58.658 57.688
sparse A 60.685 76.321 63.764 69.644 65.616 64.723 69.157 64.932
sparse B 66.201 69.044 64.881 53.155 72.393 57.079 80.617 68.992
reordered A 46.601 19.706 27.844 54.304 51.010 42.845 55.467 58.617
reordered B 37.523 19.790 27.561 72.949 48.992 40.790 52.120 46.470
insert A 19.753 30.522 28.184 10.400 10.611 8.614 5.930 14.992
insert B 67.203 16.227 11.186 9.946 4.755 4.919 6.195 6.364
```

## 再実行

キャッシュ済みのパッケージを使用し、リポジトリ直下から新しい `artifacts/keyless` に作成する。計測は別の PowerShell セッションで行う。

```powershell
$root="$PWD/artifacts/keyless"
New-Item -ItemType Directory "$root/Core","$root/tmp","$root/bench" | Out-Null
$env:TEMP=$env:TMP="$root/tmp"
'<configuration><packageSources><clear/></packageSources></configuration>' | Set-Content "$root/offline.config"
git ls-tree -r --name-only 8f358bb Core | ForEach-Object {
    git show "8f358bb:$_" | Set-Content "$root/$_" -Encoding utf8
}
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net9.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><ProjectReference Include="../../../Core/Core.csproj"/></ItemGroup>
</Project>
'@ | Set-Content "$root/bench/bench.csproj"
@'
using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;
using DbEvidence;

var ctx=new AssemblyLoadContext("baseline");
ctx.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
var setup=ctx.LoadFromAssemblyPath(typeof(Bench).Assembly.Location).GetType("Bench")!
    .GetMethod("Setup")!.CreateDelegate<Func<string,Func<(double,long,int,string)>>>();
Console.WriteLine($"{Environment.Version} CPUs={Environment.ProcessorCount}");
foreach(var name in new[]{"copies","sparse","reordered","insert"}) {
    var runs=new[]{setup(name),Bench.Setup(name)};
    string? expected=null;
    for(int i=-2;i<8;i++) foreach(int j in new[]{i&1,1-(i&1)}) {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var (ms,bytes,n,json)=runs[j]();
        expected??=json;
        if(json!=expected)throw new Exception(name);
        if(i>=0)Console.WriteLine($"{name} {i} {"AB"[j]} {ms:F3} {bytes} {n}");
    }
}
public static class Bench {
    public static Func<(double,long,int,string)> Setup(string name) {
        var n=name is "reordered" or "insert"?3000:20000;
        string[] cols=["id","state","x","y","z","stamp"];
        var spec=new TableSpec("public",name,[],["stamp"],AutoMatch:true);
        Snapshot Make(bool sql,bool after) {
            bool flip=name=="reordered"&&(sql!=after);
            var s=new Snapshot(flip?cols.Reverse().ToArray():cols,new(),DateTimeOffset.UnixEpoch,true);
            if(!after&&name=="insert")return s;
            for(int i=0;i<n;i++) {
                int k=after?n-1-i:i;
                int v=name=="copies"?k%40:k;
                if(after&&name=="copies"&&i<(sql?7:20))continue;
                bool changed=after&&(name=="reordered"||k%500==0);
                string?[] row=[v.ToString(),changed?"new":"old",v%2==0?null:"",(v%9).ToString(),"a|b",(after?"a":"b")+i];
                if(flip)Array.Reverse(row);
                s.Rows.Add("row:"+i,row);
            }
            return s;
        }
        var pb=Make(false,false); var pa=Make(false,true);
        var sb=Make(true,false); var sa=Make(true,true);
        return ()=>{
            long start=GC.GetAllocatedBytesForCurrentThread();
            long t=Stopwatch.GetTimestamp();
            var result=Engine.Compare(pb,pa,sb,sa,spec);
            var ms=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
            return (ms,bytes,result.Count,JsonSerializer.Serialize(result));
        };
    }
}
'@ | Set-Content "$root/bench/Program.cs" -Encoding utf8
foreach($proj in "$root/Core","$root/bench") {
    dotnet restore $proj --configfile "$root/offline.config" -p:NuGetAudit=false
    if($LASTEXITCODE){throw 'restore'}
    dotnet build $proj -c Release --no-restore
    if($LASTEXITCODE){throw 'build'}
}
$env:DOTNET_TieredCompilation='0'
dotnet "$root/bench/bin/Release/net9.0/bench.dll" "$root/Core/bin/Release/net9.0/Core.dll"
```

## 回帰検査

上で作った offline.config を使用。リポジトリ直下から実行。

```powershell
$env:TEMP=$env:TMP="$PWD/artifacts/keyless/tmp"
foreach($proj in "Tests","App") {
    dotnet restore $proj --configfile artifacts/keyless/offline.config -p:NuGetAudit=false
    if($LASTEXITCODE){throw 'restore'}
}
dotnet build App -c Release --no-restore
dotnet test Tests -c Release --no-restore --filter 'FullyQualifiedName~Keyless&TestCategory!=Integration'
if ($LASTEXITCODE) {throw 'focused'}
dotnet test Tests -c Release --no-build --filter 'TestCategory!=Integration&TestCategory!=ExcelArtifact&TestCategory!=Performance&TestCategory!=HundredMillion&FullyQualifiedName!~ConfigureTests'
if ($LASTEXITCODE) {throw 'tests'}
$env:EVIDENCE_RUN_PERFORMANCE='1'
$env:EVIDENCE_PERFORMANCE_ROWS='100000'
$env:EVIDENCE_PERFORMANCE_REPORT="$PWD/artifacts/ref.txt"
dotnet test Tests -c Release --no-build --filter 'FullyQualifiedName~MeasureLargeComparisonAgainstPreviousImplementation'
Get-Content artifacts/ref.txt
```

## 隔離コピーでの変異

新規の `artifacts/mut` のみで残数を取り出す順序を反転する。seed=1 SQL で失敗を確認する。

```powershell
New-Item -Type Directory artifacts/mut/Core,artifacts/mut/Tests | Out-Null
Copy-Item Core/*.cs,Core/*.csproj artifacts/mut/Core
Copy-Item Tests/*.cs,Tests/*.csproj artifacts/mut/Tests
$file="$PWD/artifacts/mut/Core/Engine.cs"
$src=[IO.File]::ReadAllText($file)
[IO.File]::WriteAllText($file,$src.Replace('foreach(var item in b){','foreach(var item in b.Reverse()){'))
dotnet restore artifacts/mut/Tests --configfile artifacts/keyless/offline.config -p:NuGetAudit=false
dotnet test artifacts/mut/Tests -c Release --no-restore --filter FullyQualifiedName~KeylessResidualCopiesKeepTheirKeysValuesAndMultiplicity
```
