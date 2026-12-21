using System.Data;
using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using System.Globalization;
namespace HikingGuide.App.Weather;

internal static class WeatherExcel
{
    static string Column(int i)=>i<=26?((char)(64+i)).ToString():Column((i-1)/26)+Column((i-1)%26+1);
    public static void Write(string path,List<DataTable> tables,CancellationToken token){
        if(tables.Count==0)throw new InvalidOperationException("无匹配数据");
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var zip=ZipFile.Open(tmp,ZipArchiveMode.Create)){
                XNamespace x="http://schemas.openxmlformats.org/spreadsheetml/2006/main",r="http://schemas.openxmlformats.org/officeDocument/2006/relationships",rel="http://schemas.openxmlformats.org/package/2006/relationships",ct="http://schemas.openxmlformats.org/package/2006/content-types";
                void Put(string name,XElement xml){using var st=zip.CreateEntry(name).Open();xml.Save(st,SaveOptions.DisableFormatting);}
                XElement Link(int n,string type,string target)=>new(rel+"Relationship",new XAttribute("Id","rId"+n),new XAttribute("Type",r.NamespaceName+"/"+type),new XAttribute("Target",target));
                XElement Part(string target,string type)=>new(ct+"Override",new XAttribute("PartName","/xl/"+target),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml."+type+"+xml"));
                var types=new XElement(ct+"Types",new XElement(ct+"Default",new XAttribute("Extension","rels"),new XAttribute("ContentType","application/vnd.openxmlformats-package.relationships+xml")),Part("workbook.xml","sheet.main"));
                Put("_rels/.rels",new(rel+"Relationships",Link(1,"officeDocument","xl/workbook.xml")));
                var sheets=new XElement(x+"sheets");var links=new XElement(rel+"Relationships");
                links.Add(Link(100,"styles","styles.xml"));types.Add(Part("styles.xml","styles"));
                Put("xl/styles.xml",XElement.Parse("""
                    <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                    <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Calibri"/></font></fonts>
                    <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF125B70"/><bgColor indexed="64"/></patternFill></fill></fills>
                    <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
                    <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                    <cellXfs count="4"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFill="1" applyFont="1"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFill="1" applyFont="1" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="1"/></xf><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="1"/></xf></cellXfs>
                    <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                    <dxfs count="1"><dxf><font><color rgb="FF9C2500"/></font><fill><patternFill><bgColor rgb="FFFFE4CE"/></patternFill></fill></dxf></dxfs>
                    </styleSheet>
                    """));
                string[] order=["行程汇总","节点天气","逐小时","多日","模型对比","营地夜间","风险","来源","历史","月统计","快照变化"];
                int i=0;
                foreach(var t in tables.OrderBy(t=>Array.IndexOf(order,t.TableName))){
                    token.ThrowIfCancellationRequested();i++;string file=$"worksheets/sheet{i}.xml";
                    sheets.Add(new XElement(x+"sheet",new XAttribute("name",$"{i:00} {t.TableName}"),new XAttribute("sheetId",i),new XAttribute(r+"id","rId"+i)));
                    links.Add(Link(i,"worksheet",file));types.Add(Part(file,"worksheet"));
                    bool horizontal=t.TableName.StartsWith("横向");
                    var data=new XElement(x+"sheetData");var widths=new XElement(x+"cols");
                    var names=t.Columns.Cast<DataColumn>().Select(c=>c.ColumnName).ToArray();
                    for(int j=0;j<names.Length;j++){
                        int w=t.Rows.Cast<DataRow>().Take(100).Select(a=>a[j].ToString()?.Length??0).Append(names[j].Length).Max();
                        widths.Add(new XElement(x+"col",new XAttribute("min",j+1),new XAttribute("max",j+1),new XAttribute("width",t.TableName.StartsWith("横向")?(j==0?Math.Clamp(2*w+2,24,50):Math.Clamp(w+2,15,23)):Math.Clamp(2*w+2,12,50)),new XAttribute("customWidth",1)));
                    }
                    for(int row=0;row<=t.Rows.Count;row++){
                        token.ThrowIfCancellationRequested();
                        var line=new XElement(x+"row",new XAttribute("r",row+1));
                        bool sky=horizontal&&row>0&&t.Rows[row-1][0].ToString()!.EndsWith("天气");
                        if(horizontal&&(row==0||sky))line.Add(new XAttribute("ht",row==0?53:36),new XAttribute("customHeight",1));
                        for(int j=0;j<names.Length;j++){
                            object val=row==0?names[j]:t.Rows[row-1][j];if(val is DBNull)continue;
                            var c=new XElement(x+"c",new XAttribute("r",Column(j+1)+(row+1)));
                            if(horizontal&&row==0&&j>0&&names[j].Length>=20&&names[j][4]=='-'&&names[j][7]=='-'&&names[j][10]==' ')
                                val=names[j][..10]+"\n"+names[j][11..].Replace(" UTC","\nUTC");
                            if(sky&&j>0&&val is string weather&&weather.Length>0){
                                var icon=weather.Contains('雷')?"⚡":weather.Contains('雪')?"❄":weather.Contains('雨')?"☂":weather.Contains('雾')?"≡":weather.Contains('晴')?"☀":"☁";
                                val=icon+"\n"+weather;
                            }
                            if(horizontal)c.Add(new XAttribute("s",row==0?2:j==0?1:3));
                            else if(row==0)c.Add(new XAttribute("s",1));
                            if(val is double d)c.Add(new XElement(x+"v",d.ToString("G15",CultureInfo.InvariantCulture)));
                            else c.Add(new XAttribute("t","inlineStr"),new XElement(x+"is",new XElement(x+"t",val.ToString())));
                            line.Add(c);
                        }
                        data.Add(line);
                    }
                    var page=new XElement(x+"worksheet",new XElement(x+"sheetViews",new XElement(x+"sheetView",new XAttribute("workbookViewId",0),new XElement(x+"pane",new XAttribute("ySplit",1),t.TableName.StartsWith("横向")?new XAttribute("xSplit",1):null,new XAttribute("topLeftCell",t.TableName.StartsWith("横向")?"B2":"A2"),new XAttribute("state","frozen")))),widths,data,horizontal?null:new XElement(x+"autoFilter",new XAttribute("ref","A1:"+Column(names.Length)+(t.Rows.Count+1))));
                    var risk=Array.FindIndex(names,n=>n.Contains("风险")||n=="本地规则"||n=="分歧");
                    if(risk>=0&&t.Rows.Count>0){
                        var col=Column(risk+1);
                        page.Add(new XElement(x+"conditionalFormatting",new XAttribute("sqref",$"{col}2:{col}{t.Rows.Count+1}"),new XElement(x+"cfRule",new XAttribute("type","expression"),new XAttribute("dxfId",0),new XAttribute("priority",1),new XElement(x+"formula",$"LEN({col}2)>0"))));
                    }
                    Put("xl/"+file,page);
                }
                Put("xl/workbook.xml",new(x+"workbook",new XAttribute(XNamespace.Xmlns+"r",r),sheets));Put("xl/_rels/workbook.xml.rels",links);Put("[Content_Types].xml",types);
            }
            File.Move(tmp,path,true);
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
}
