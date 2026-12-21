# 自動比較の順位付けを再測定する

[監査結果](QUALITY-AUDIT.md) の A は `6c1dac2`、B は作業ツリー。Windows、.NET 9 Release。別々の AssemblyLoadContext に同じ計測コードと各 Core を読み込む。入力生成・GC・JSON・署名は計測外。どのケースも並列比較の閾値未満なので、割当は呼出スレッドだけを測る。全行を更新し、SQL の ID を17ずらす。wide は ID と更新列以外を定数または NULL とした極端な例。

## 実測値

初回と再測定の各行はペア番号 0～7 の順で ms。監査表は2回を合わせた中央値。割当バイト数は版・ケースごとに全回同値。末尾は両版・全反復で照合した比較結果全体の JSON（UTF-8）の SHA-256。

```text
dense A  399.196 511.059 406.733 434.547 546.166 424.204 629.220 207.816
dense B  332.212 563.620 197.885 347.025 328.505 383.459 468.347 372.883
duplicates A  307.331 210.195 641.604 325.470 381.832 347.197 341.319 326.488
duplicates B  491.279 600.366 473.965 205.850 171.838 395.195 324.027 150.820
wide A  317.969 314.612 314.313 843.656 416.071 114.055 395.819 469.544
wide B  85.183 146.696 867.985 197.684 291.890 221.948 233.792 232.075

dense A  415.014 257.752 450.351 488.886 338.728 274.494 413.936 325.571
dense B  379.548 488.126 256.342 379.273 372.772 391.748 358.560 370.764
duplicates A  314.367 346.481 319.316 659.696 749.968 349.573 197.320 181.682
duplicates B  800.264 250.164 212.879 256.631 458.745 558.799 484.104 393.519
wide A  292.050 210.306 616.289 507.437 456.725 266.085 282.327 316.934
wide B  143.051 148.037 431.675 216.822 88.509 193.695 164.131 176.399

dense 77FE292EB6E35BF67240E4A2BE273A66F97EC909A55C1B9B76EBEB46969AE7D6
duplicates 4CEFF8B3FC43C1EA28CB1931E9918FA3EFA2125F6500F21FFBD835D72E1EBA88
wide 4A87B693B727D083EA5329ADB86E83AC1B1F11EE1B988C3E312673CB31C064F5
```

## 再実行の実測値

同じ手順を別プロセスで2回再実行。各ケースとも全回で上記の署名と一致。時刻はms、各行はペア番号順。

```text
run 2
dense A  415.014 257.752 450.351 488.886 338.728 274.494 413.936 325.571
dense B  379.548 488.126 256.342 379.273 372.772 391.748 358.560 370.764
duplicates A  314.367 346.481 319.316 659.696 749.968 349.573 197.320 181.682
duplicates B  800.264 250.164 212.879 256.631 458.745 558.799 484.104 393.519
wide A  292.050 210.306 616.289 507.437 456.725 266.085 282.327 316.934
wide B  143.051 148.037 431.675 216.822 88.509 193.695 164.131 176.399
run 3
dense A  396.475 325.143 414.610 415.500 402.401 403.767 417.868 404.054
dense B  361.544 304.857 345.665 381.327 395.397 206.905 387.472 500.026
duplicates A  315.553 340.953 299.450 349.497 184.353 185.977 416.070 252.529
duplicates B  332.263 179.934 292.582 277.352 291.441 361.690 348.759 202.622
wide A  207.885 352.523 350.072 365.554 312.432 321.964 318.710 322.485
wide B  195.087 173.103 158.740 177.440 175.119 125.563 180.175 53.807
```

## 再現手順

リポジトリ直下で PowerShell を使用。新しい `artifacts/rank` と復元済みの NuGet キャッシュを使う。

```powershell
$root = "$PWD/artifacts/rank"
New-Item -ItemType Directory "$root/base","$root/bench","$root/tmp" | Out-Null
$env:TEMP=$env:TMP="$root/tmp"
git archive --format=zip --output="$root/base.zip" 6c1dac2 Core
Expand-Archive "$root/base.zip" "$root/base"
'<configuration><packageSources><clear /></packageSources></configuration>' | Set-Content "$root/offline.config"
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

var ctx = new AssemblyLoadContext("baseline");
ctx.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
var baseline = ctx.LoadFromAssemblyPath(typeof(Bench).Assembly.Location).GetType("Bench")!
    .GetMethod("Setup")!.CreateDelegate<Func<string,Func<(double,long,string)>>>();
Console.WriteLine($"{Environment.Version} CPUs={Environment.ProcessorCount}");
foreach (var name in new[]{"dense","duplicates","wide"}) {
    var runs = new[]{baseline(name),Bench.Setup(name)};
    string? signature=null;
    for (int i=-2;i<8;i++) foreach (int j in new[]{i&1,1-(i&1)}) {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var (ms,bytes,hash)=runs[j]();
        signature??=hash;
        if (signature!=hash) throw new Exception(name);
        if (i>=0) Console.WriteLine($"{name} {i} {"AB"[j]} {ms:F3} {bytes}");
    }
    Console.WriteLine($"{name} {signature}");
}
public static class Bench {
    public static Func<(double,long,string)> Setup(string name) {
        var (n,w)=name=="wide"?(1000,300):(12000,24);
        var cols=Enumerable.Range(0,w).Select(i=>"c"+i).ToArray();
        var spec=new TableSpec("public",name,["c0"],[],AutoMatch:true);
        (Snapshot,Snapshot) Make(int count,int offset) {
            var b=new Snapshot(cols,new(StringComparer.Ordinal),DateTimeOffset.UnixEpoch);
            var a=b with {Rows=new(StringComparer.Ordinal)};
            for(int i=0;i<count;i++) {
                var id=(i+offset).ToString("D6");
                var row=new string?[w]; row[0]=id;
                for(int k=1;k<w-1;k++) row[k]=name switch {
                    "dense" => ((i+offset+k)% (n/k+1)).ToString(),
                    "duplicates" => (i+k)%7==0?null:((i+k)%5).ToString(),
                    _ => k%2==0?null:"constant"
                };
                row[^1]="old"; b.Rows.Add(id,row);
                var next=row.ToArray(); next[^1]="new"; a.Rows.Add(id,next);
            }
            return (b,a);
        }
        var (pb,pa)=Make(n,0);
        var (sb,sa)=Make(name=="duplicates"?n*3/4:n,17);
        return () => {
            var start=GC.GetAllocatedBytesForCurrentThread();
            var t=Stopwatch.GetTimestamp();
            var result=Engine.Compare(pb,pa,sb,sa,spec);
            var ms=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            var bytes=GC.GetAllocatedBytesForCurrentThread()-start;
            return (ms,bytes,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(result))));
        };
    }
}
'@ | Set-Content "$root/bench/Program.cs"
foreach ($proj in "$root/base/Core","$root/bench") {
    dotnet restore $proj --configfile "$root/offline.config" -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw "restore" }
    dotnet build $proj -c Release --no-restore
    if ($LASTEXITCODE) { throw "build" }
}
$env:DOTNET_TieredCompilation='0'
dotnet "$root/bench/bin/Release/net9.0/bench.dll" "$root/base/Core/bin/Release/net9.0/Core.dll"
```
