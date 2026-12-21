using System.IO;
using HikingGuide.Infrastructure.Elevation;
namespace HikingGuide.App;

public partial class DemDatabaseWindow
{
    internal async Task StressDem(string dir,Action<string> log)
    {
        var engine=Engine;
        engine.Save(new(Mode:3,MapZ:11));
        var original=engine.Cache;
        var batch=(from y in Enumerable.Range(832,32) from x in Enumerable.Range(1472,64)
                   select new OnlineDem.Tile(OnlineDem.Map,11,x,y)).ToArray();
        void Assert(bool ok,string label){
            if(!ok)throw new IOException(label);
            log("OK "+label);
        }
        log($"{DateTime.Now:O} {Environment.ProcessPath}");
        if(dir.EndsWith("-pause")){
            try{await Run(batch,i=>{if(i==64)job!.Cancel();});}
            catch(OperationCanceledException){}
            Assert(File.Exists(Journal)&&engine.Files(true).Length==64,"paused 64/2048 with journal");
            return;
        }
        if(dir.EndsWith("-resume")){
            var before=engine.Files(true).ToDictionary(f=>f.Name,f=>f.LastWriteTimeUtc);
            Assert(before.Count>0&&File.Exists(Journal),"restart "+before.Count);
            await Run(null,i=>{if(i%128==0)log($"{DateTime.Now:O} {i}/2048 HTTP {engine.NetworkCount}");});
            Assert(!File.Exists(Journal)&&batch.All(t=>File.Exists(engine.PathOf(t,true))),"2048 files");
            Assert(before.All(p=>File.GetLastWriteTimeUtc(Path.Combine(original,"offline",p.Key))==p.Value),"existing files unchanged");
            log($"bytes {engine.Files(true).Sum(f=>f.Length)}");
            return;
        }
        var to=Directory.CreateDirectory("D:/EasyHiking-2048-"+Guid.NewGuid()).FullName;
        var target=Path.Combine(to,"EasyHiking-Terrarium-v1");
        log(to);
        void Intact()=>Assert(engine.Cache==original&&!Directory.EnumerateFileSystemEntries(to).Any(),"unchanged source and no partial");
        if(dir.EndsWith("-space")){
            try{await Transfer(to,target);throw new InvalidOperationException();}
            catch(IOException ex)when(ex.Message.Contains("空间不足")){log(ex.Message);}
            Intact();return;
        }
        Assert(engine.Files(true).Length==2048,"migration source count");
        await Transfer(to,target,i=>{if(i==128){log("cancel at 128");job!.Cancel();}});
        Intact();
        try{
            await Transfer(to,target,i=>{if(i==96)throw new IOException("injected disk full",unchecked((int)0x80070070));});
            throw new InvalidOperationException();
        }catch(IOException ex)when(ex.Message.Contains("空间不足")){log(ex.Message);}
        Intact();
        await Transfer(to,target);
        Assert(engine.Files(true).Length==2048&&engine.Cache==target,"migrated 2048");
    }
}
