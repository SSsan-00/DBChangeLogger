using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using static DbEvidence.Engine;

namespace DbEvidence;

// 1回の比較につき1冊。各表のセルをXMLとプレビューに同時に渡し、中間XMLを保持・再解析しない。
public sealed class EvidenceWorkbook : IDisposable
{
    internal const string Namespace="urn:schemas-microsoft-com:office:spreadsheet";
    const string White="#ffffff", Header="#d9e2f3", Pass="#e2f0d9", Deleted="#dddddd",
        Fail="#ffc7ce", Updated="#fff2cc", Added="#ddebf7";
    static readonly XNamespace ss=Namespace;
    static readonly Dictionary<string,string> Styles=new[]{White,Header,Pass,Deleted,Fail,Updated,Added}
        .ToDictionary(color=>color,color=>"C"+color[1..]);
    // 直接追記するのは固定タグだけ。スタイルIDは上記7色の定数から生成する。
    static readonly Dictionary<string,string> CellStart=Styles.ToDictionary(s=>s.Key,
        s=>$"<ss:Cell ss:StyleID=\"{s.Value}\"><ss:Data ss:Type=\"String\" xml:space=\"preserve\">");
    readonly StringBuilder xml=new("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
    readonly XmlWriter writer;
    readonly StringBuilder? html, text;
    readonly List<PreviewCell[]>? preview;
    readonly List<ResultSummary> results=[];
    int rowCount, columnCount;

    public EvidenceWorkbook() : this(true) => preview=[];

    internal EvidenceWorkbook(bool spreadsheetOnly)
    {
        if(!spreadsheetOnly) {
            html=new StringBuilder("<html><head><meta charset='utf-8'></head><body><table xmlns:x='urn:schemas-microsoft-com:office:excel' border='1' style='border-collapse:collapse'>");
            text=new();
        }
        writer=XmlWriter.Create(xml,new XmlWriterSettings{OmitXmlDeclaration=true});
        writer.WriteStartElement("Workbook",Namespace);
        writer.WriteAttributeString("xmlns","ss",null,Namespace);
        var styles=new XElement(ss+"Styles",Styles.Select(style=>
            new XElement(ss+"Style",new XAttribute(ss+"ID",style.Value),
                new XElement(ss+"NumberFormat",new XAttribute(ss+"Format","@")),
                new XElement(ss+"Alignment",new XAttribute(ss+"Vertical","Top")),
                new XElement(ss+"Interior",new XAttribute(ss+"Color",style.Key),new XAttribute(ss+"Pattern","Solid")),
                new XElement(ss+"Borders",new[]{"Bottom","Left","Right","Top"}.Select(side=>
                    new XElement(ss+"Border",new XAttribute(ss+"Position",side),
                        new XAttribute(ss+"LineStyle","Continuous"),new XAttribute(ss+"Weight",1)))))));
        styles.WriteTo(writer);
        writer.WriteStartElement("Worksheet",Namespace);
        writer.WriteAttributeString("ss","Name",Namespace,"Evidence");
        writer.WriteStartElement("Table",Namespace);
    }

    public void Add(Snapshot pb,Snapshot pa,Snapshot sb,Snapshot sa,TableSpec spec,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var changes=Compare(pb,pa,sb,sa,spec,token);
        WriteTable(pb.Columns,changes,spec,token);
        foreach(var e in changes) {
            token.ThrowIfCancellationRequested();
            // Compareの変更列は重複がない。両側同じ列なら和集合の作成を省く。
            var changed=e.Pg.Changed.AsSpan().SequenceEqual(e.Sql.Changed)?e.Pg.Changed:e.Pg.Changed.Union(e.Sql.Changed);
            results.Add(new(e.Key,e.Pg.Operation,e.Sql.Operation,string.Join(", ",changed.Select(i=>pb.Columns[i])),e.Match?"一致":"不一致",spec.Name));
        }
    }

    public (string Xml,ResultSummary[] Results,EvidencePreview Preview) Finish(CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var output=CompleteXml();
        token.ThrowIfCancellationRequested();
        return (output,results.ToArray(),new(preview!.ToArray(),columnCount));
    }

    internal (string Html,string Text,string SpreadsheetXml) Render(string[] columns,List<Evidence> evidence,TableSpec spec,CancellationToken token)
    {
        WriteTable(columns,evidence,spec,token);
        return (html?.Append("</table></body></html>").ToString()??"",text?.ToString()??"",CompleteXml());
    }

    string CompleteXml()
    {
        if(rowCount==0)throw new InvalidOperationException("出力対象のテーブルがありません。");
        writer.WriteEndDocument();
        writer.Flush();
        return xml.ToString();
    }

    public void Dispose()=>writer.Dispose();

    void Row(ReadOnlySpan<(string Value,string Color)> cells,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        rowCount++;
        writer.WriteStartElement("Row",Namespace);
        // 開始タグを閉じてから、固定タグとXmlWriterの出力を同じ順序で連結する。
        if(!cells.IsEmpty){writer.WriteString("");writer.Flush();}
        html?.Append("<tr>");
        var line=preview==null?null:new PreviewCell[cells.Length];
        for(var i=0;i<cells.Length;i++) {
            var (value,color)=cells[i];
            if(value.Length>32767)throw new InvalidOperationException(ExcelLimitError);
            if(html!=null) {
                html.Append("<td x:str style='mso-number-format:\"\\@\";white-space:pre-wrap;background-color:")
                    .Append(color).Append("'><span style='mso-spacerun:yes'>").Append(WebUtility.HtmlEncode(value)).Append("</span></td>");
                if(i!=0)text!.Append('\t');
                if(value.Length>0&&"=+-@".Contains(value[0]))text!.Append('\'');
                text!.Append(value);
            }
            // 文字列書式とString型の両方を維持。XMLのエスケープ・不正文字の検査はXmlWriterに任せる。
            xml.Append(CellStart[color]);
            writer.WriteString(value);
            writer.Flush();
            xml.Append("</ss:Data></ss:Cell>");
            // 列名や条件の改行はXMLを読み戻したときと同じLFにする。行値はVisibleで変換済み。
            if(line!=null)line[i]=PreviewCell.Create(value.Replace("\r\n","\n").Replace('\r','\n'),color,i==0?null:line[i-1]);
        }
        writer.WriteEndElement();
        html?.Append("</tr>");
        text?.AppendLine();
        if(line!=null)preview!.Add(line);
        columnCount=Math.Max(columnCount,cells.Length);
    }

    static string Visible(string? value)=>value switch {
        null=>"〈NULL〉", ""=>"〈空文字〉",
        _=>value.Replace("\r","\\r").Replace("\n","\\n").Replace("\t","\\t")
    };

    void WriteTable(string[] columns,List<Evidence> evidence,TableSpec spec,CancellationToken token)
    {
        int pgCount=0,sqlCount=0;
        foreach(var e in evidence) {
            if(e.Pg.Operation!="変更なし")pgCount++;
            if(e.Sql.Operation!="変更なし")sqlCount++;
        }
        var sort=spec.AutoMatch&&spec.MatchKeys==null?evidence.FirstOrDefault()?.SortColumns:null;
        var filters=spec.Conditions;
        var condition=filters.Length==0?"":" / 条件: "+string.Concat(filters.Select((f,i)=>
            (i==0?"":" "+spec.JoinBefore(i)+" ")+$"({f.Column} {f.Operator} {f.Value}"+(f.Operator=="範囲"?$"〜{f.Upper}":"")+")"));
        var labels=new List<string>{"対象: "+spec.Name+condition};
        if(spec.Columns is {Length:>0})labels.Add("取得列: "+string.Join(", ",columns));
        if(spec.Ignored.Length>0)labels.Add("除外列: "+string.Join(", ",spec.Ignored));
        if(sort is {Length:>0})labels.Add("ソート: "+string.Join(" → ",sort));
        if(spec.MatchKeys is {Length:>0})labels.Add("DB間の対応列: "+string.Join(", ",spec.MatchKeys)+(spec.BusinessIdentity?"（操作前後の識別にも使用）":""));
        if(spec.ComparisonIgnored is {Length:>0})labels.Add("DB間判定の除外列: "+string.Join(", ",spec.ComparisonIgnored));

        // 各表に前後の見出しと列名、間の空行、判定の計6行。表と表の間にも空行を入れる。
        var dataRows=evidence.Count==0?0:(long)Math.Max(1,pgCount)+Math.Max(1,sqlCount);
        if(rowCount+(rowCount==0?0:1)+labels.Count+6+2*dataRows>1048576||columns.Length>16382)
            throw new InvalidOperationException(ExcelLimitError);
        if(rowCount!=0)Row([],token);
        foreach(var label in labels)Row([(label,White)],token);

        var cells=new (string Value,string Color)[columns.Length+2];
        var changed=new bool[columns.Length];
        foreach(var before in new[]{true,false}) {
            if(!before)Row([],token);
            Row([(before?"操作前":"操作後",White)],token);
            cells[0]=("DB",Header);
            cells[1]=("操作",Header);
            for(var i=0;i<columns.Length;i++)cells[i+2]=(columns[i],Header);
            Row(cells,token);
            foreach(var (db,pg,count) in new[]{("PostgreSQL",true,pgCount),("SQL Server",false,sqlCount)}) {
                cells[0]=(db,White);
                if(count==0) {
                    if(evidence.Count==0)continue;
                    cells[1]=("変更なし",White);
                    Array.Fill(cells,("",White),2,columns.Length);
                    Row(cells,token);
                    continue;
                }
                foreach(var e in evidence) {
                    var c=pg?e.Pg:e.Sql;
                    if(c.Operation=="変更なし")continue;
                    var color=c.Operation switch {"追加"=>Added,"削除"=>Deleted,_=>White};
                    cells[1]=(c.Operation,color);
                    var values=before?c.Before:c.After;
                    var missing=before&&c.Operation=="更新"?"〈対応不明〉":"〈行なし〉";
                    Array.Clear(changed);
                    foreach(var i in c.Changed)if((uint)i<(uint)changed.Length)changed[i]=true;
                    for(var i=0;i<columns.Length;i++)
                        cells[i+2]=(values==null?missing:Visible(values[i]),color==White&&changed[i]?Updated:color);
                    Row(cells,token);
                }
            }
        }
        var different=pgCount==sqlCount?evidence.SelectMany(e=>e.Different).ToHashSet():null;
        var excluded=spec.Ignored.Concat(spec.ComparisonIgnored??[]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        cells[0]=("判定",Header);
        cells[1]=("",White);
        for(var i=0;i<columns.Length;i++)
            cells[i+2]=different==null?("×",Fail):excluded.Contains(columns[i])?("除外",White):different.Contains(i)?("×",Fail):("◯",Pass);
        Row(cells,token);
    }
}
