using HikingGuide.Core.Geometry;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Net;

namespace HikingGuide.Infrastructure.Elevation;

public sealed record DemPolicy(bool Map=true,bool Aws=true,bool AwsFirst=false,int Mode=0,bool Offline=false,
    bool Fetch=true,int MapZ=12,int AwsZ=13,int LimitMb=5120,bool Nearest=false,bool Fallback=false,bool Mirror=false,string Folder="");
public sealed partial class OnlineDem
{
    public static readonly Guid Auto=new("e65b70a1-9e76-4bbe-880b-105088c6d230"),
        Map=new("e65b70a1-9e76-4bbe-880b-105088c6d231"),Aws=new("e65b70a1-9e76-4bbe-880b-105088c6d232");
    public static bool Remote(Guid id)=>id==Map||id==Aws;
    public static string Name(Guid id)=>id==Map?"Mapterhorn":id==Aws?"AWS Terrain Tiles":"自动高程";
    public static int Size(Guid id)=>id==Map?512:256;
    public static string Url(Guid id)=>id==Map?"https://tiles.mapterhorn.com":"https://elevation-tiles-prod.s3.amazonaws.com/terrarium";
    public const string MirrorUrl="https://s3.amazonaws.com/elevation-tiles-prod/terrarium";
    public string Endpoint(Tile t)=>Policy.Mirror&&t.Id==Aws?t.Address.Replace(Url(Aws),MirrorUrl):t.Address;
    public static string Ext(Guid id)=>id==Map?".webp":".png";
    public static double Decode(int r,int g,int b)=>256*r+g+b/256d-32768;
    public static (double X,double Y) XY(double lat,double lon,int z){
        if(!double.IsFinite(lat+lon)||Math.Abs(lat)>85.0511287798066||Math.Abs(lon)>180||z is <0 or >15)throw new ArgumentException("超出 Web Mercator 范围");
        var n=1<<z;return ((lon+180)/360*n,(1-Math.Asinh(Math.Tan(lat*Math.PI/180))/Math.PI)*.5*n);
    }
    readonly string root;
    readonly Func<byte[],int,float[]> decode;
    public DemPolicy Policy{get;private set;}=new();
    public string Cache=>Path.Combine(Policy.Folder.Length==0?root:Policy.Folder,"EasyHiking-Terrarium-v1");
    public string FileName=>Path.Combine(root,"online-dem.json");
    public OnlineDem(string path,Func<byte[],int,float[]> decoder){
        root=path;decode=decoder;
        try{if(File.Exists(FileName)&&JsonSerializer.Deserialize<DemPolicy>(File.ReadAllBytes(FileName)) is {} p&&Valid(p))Policy=p;}
        catch{Policy=new(Offline:true);}
    }
    static bool Valid(DemPolicy p)=>p.MapZ is >=0 and <=12 && p.AwsZ is >=0 and <=15&&p.Mode is >=0 and <=3&&p.LimitMb>0&&p.Folder!=null;
    public static void Write(string path,byte[] bytes){
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp=path+"."+Guid.NewGuid()+".tmp";
        try{File.WriteAllBytes(tmp,bytes);File.Move(tmp,path,true);}finally{File.Delete(tmp);}
    }
    CancellationTokenSource epoch=new();
    public void Save(DemPolicy p){
        if(!Valid(p))throw new ArgumentException("参数超出范围");
        if(p.Folder.Length>0&&(!Path.IsPathFullyQualified(p.Folder)||p.Folder.StartsWith(@"\\")||!Directory.Exists(p.Folder)))throw new IOException("请选择现有本地绝对目录");
        if(p==Policy&&File.Exists(FileName))return;
        Write(FileName,JsonSerializer.SerializeToUtf8Bytes(p));Policy=p;
        Interlocked.Exchange(ref epoch,new()).Cancel();ClearMemory();
    }
    public void ClearMemory(){lock(memory){memory.Clear();fifo.Clear();}fail.Clear();}
    public int Level(Guid id,int? z=null)=>Math.Min(id==Map?Policy.MapZ:Policy.AwsZ,Math.Max(0,(z??16)+(id==Map?0:1)));
    public bool Enabled(Guid id)=>id==Map?Policy.Map:Policy.Aws;
    public Guid[] Order=>Policy.AwsFirst?[Aws,Map]:[Map,Aws];
    public IEnumerable<DemDatabase> Choices(string local){
        foreach(var id in new[]{Auto}.Concat(Order).Where(i=>i==Auto||Enabled(i)&&Policy.Mode!=2)){
            var hash=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"terr2{id}{Policy}{(id==Auto?local:"")}")));
            yield return new(id,Name(id),root,"多源，垂直基准未统一",true,DemDatabaseStatus.Ready,hash,0);
        }
    }
    public record Tile(Guid Id,int Z,int X,int Y){
        public string Key=>$"{(Id==Map?"m512":"a256")}-{Z}-{X}-{Y}{Ext(Id)}";
        public string Address=>$"{Url(Id)}/{Z}/{X}/{Y}{Ext(Id)}";
    }
    public string PathOf(Tile t,bool keep)=>Path.Combine(Cache,keep?"offline":"temporary",t.Key);
    static readonly HttpClient client=new(){Timeout=TimeSpan.FromSeconds(14)};
    readonly SemaphoreSlim slots=new(3);
    readonly ConcurrentDictionary<string,Lazy<Task<float[]>>> requests=new();
    readonly ConcurrentDictionary<string,DateTime> fail=new();
    readonly Dictionary<string,(float[] Data,DateTime Until)> memory=new();
    readonly Queue<string> fifo=new();
    readonly ConcurrentDictionary<Guid,int> errors=new();
    public int NetworkCount;
    public async Task<float[]> Read(Tile t,bool manual,CancellationToken ct,bool refresh=false){
        var session=epoch;
        var key=PathOf(t,false);
        ct.ThrowIfCancellationRequested();
        if(!refresh)lock(memory)if(memory.TryGetValue(key,out var v)&&(v.Until>DateTime.UtcNow||Policy.Offline||Policy.Mode==2))return v.Data;
        var tag=key+refresh+manual+session.GetHashCode();
        var lazy=requests.GetOrAdd(tag,unused=>new(()=>Task.Run(async()=>{
            try{return await Load(t,key,manual,refresh,session.Token);}
            finally{requests.TryRemove(tag,out _);}
        })));
        return await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
    }
    async Task<float[]> Load(Tile t,string path,bool manual,bool refresh,CancellationToken ct){
        await slots.WaitAsync(ct);
        try{
            float[] Remember(byte[] bytes,DateTime expires){
                var data=decode(bytes,Size(t.Id));ct.ThrowIfCancellationRequested();
                lock(memory){
                    if(!memory.ContainsKey(path))fifo.Enqueue(path);memory[path]=(data,expires);
                    while(memory.Count>40)memory.Remove(fifo.Dequeue());
                }
                return data;
            }
            var keep=PathOf(t,true);
            bool offline=Policy.Offline||Policy.Mode==2||(!manual&&!Policy.Fetch);
            var expiry=path+".expires";
            if(!refresh)foreach(var f in new[]{keep,path}){
                if(!File.Exists(f))continue;
                if(f==path&&!offline&&File.Exists(expiry)&&File.GetLastWriteTimeUtc(expiry)<DateTime.UtcNow)continue;
                try{return Remember(File.ReadAllBytes(f),f==keep?DateTime.MaxValue:File.GetLastWriteTimeUtc(expiry));}catch(InvalidDataException){}
            }
            if(offline||!Enabled(t.Id))throw new IOException("未命中缓存或已停用");
            var host=Url(t.Id);
            if(fail.GetValueOrDefault(host)>DateTime.UtcNow||fail.GetValueOrDefault(path)>DateTime.UtcNow)throw new IOException("服务或瓦片冷却中");
            try{
                for(int i=0;;i++){
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref NetworkCount);
                    using var req=new HttpRequestMessage(HttpMethod.Get,Endpoint(t));
                    req.Headers.UserAgent.ParseAdd("EasyHiking/2.1.0 (+https://github.com/gyleslee/EasyHiking)");
                    if(!refresh&&File.Exists(path)&&File.Exists(path+".etag"))req.Headers.TryAddWithoutValidation("If-None-Match",File.ReadAllText(path+".etag"));
                    using var r=await client.SendAsync(req,ct);
                    if(r.StatusCode==HttpStatusCode.TooManyRequests||r.Headers.RetryAfter!=null){
                        var h=r.Headers.RetryAfter;fail[host]=h?.Date?.UtcDateTime??DateTime.UtcNow.Add(h?.Delta??TimeSpan.FromMinutes(2));throw new IOException("服务限流 "+(int)r.StatusCode);
                    }
                    if((int)r.StatusCode>=500&&i<2){await Task.Delay(500<<i,ct);continue;}
                    var unchanged=r.StatusCode==HttpStatusCode.NotModified;
                    if(!unchanged)r.EnsureSuccessStatusCode();
                    var bytes=unchanged?File.ReadAllBytes(path):await r.Content.ReadAsByteArrayAsync(ct);
                    var until=r.Headers.CacheControl?.MaxAge is {} age?DateTime.UtcNow+age:r.Content.Headers.Expires?.UtcDateTime??DateTime.UtcNow.AddDays(7);
                    if(r.Headers.CacheControl?.NoCache==true)until=DateTime.UtcNow;
                    var a=Remember(bytes,until);errors[t.Id]=0;
                    if(r.Headers.CacheControl?.NoStore==true){lock(memory)memory.Remove(path);return a;}
                    if(!unchanged){
                        Write(path,bytes);if(r.Headers.ETag is {} et)Write(path+".etag",System.Text.Encoding.ASCII.GetBytes(et.ToString()));else File.Delete(path+".etag");
                    }
                    Write(expiry,[]);
                    File.SetLastWriteTimeUtc(expiry,r.Headers.CacheControl?.NoCache==true?DateTime.UtcNow:until);
                    if(NetworkCount%32==1)_=Task.Run(()=>{try{Trim();}catch(IOException){}});
                    return a;
                }
            }catch(Exception ex)when(!ct.IsCancellationRequested){
                fail[path]=DateTime.UtcNow.AddMinutes(1);
                if(ex is not HttpRequestException{StatusCode:HttpStatusCode.NotFound}&&errors.AddOrUpdate(t.Id,1,(_,n)=>n+1)>=4&&fail.GetValueOrDefault(host)<DateTime.UtcNow)fail[host]=DateTime.UtcNow.AddSeconds(45);
                throw;
            }
        }finally{slots.Release();}
    }
    public FileInfo[] Files(bool keep){
        var dir=new DirectoryInfo(Path.Combine(Cache,keep?"offline":"temporary"));
        return !dir.Exists?[]:dir.GetFiles().Where(f=>System.Text.RegularExpressions.Regex.IsMatch(f.Name,@"^(m512-\d+-\d+-\d+\.webp|a256-\d+-\d+-\d+\.png)$")).ToArray();
    }
    public void Trim(bool clear=false){
        long sum=0;foreach(var f in Files(false).OrderByDescending(x=>x.LastWriteTimeUtc))
            if(clear||(sum+=f.Length)>Policy.LimitMb*1048576L){File.Delete(f.FullName);File.Delete(f.FullName+".etag");File.Delete(f.FullName+".expires");}
        if(clear)ClearMemory();
    }
    public async Task Pin(Tile tile,CancellationToken ct){
        await Read(tile,true,ct);var dest=PathOf(tile,true);
        if(File.Exists(dest))try{decode(File.ReadAllBytes(dest),Size(tile.Id));return;}catch(InvalidDataException){}
        var b=await File.ReadAllBytesAsync(PathOf(tile,false),ct);decode(b,Size(tile.Id));ct.ThrowIfCancellationRequested();Write(dest,b);
    }
    public sealed class Grid(OnlineDem owner,Guid id,int z,CancellationToken ct){
        readonly Dictionary<(int,int),float[]> tiles=[];
        public bool Downloaded;
        public double? At(GeoCoordinate p){
            var (x,y)=XY(p.Latitude,p.Longitude,z);var n=Size(id);var total=n<<z;
            double? Pixel(int a,int b){
                a=(a+total)%total;b=Math.Clamp(b,0,total-1);
                var key=(a/n,b/n);
                if(!tiles.TryGetValue(key,out var values)){
                    var t=new Tile(id,z,key.Item1,key.Item2);
                    var before=owner.NetworkCount;
                    values=owner.Read(t,false,ct).GetAwaiter().GetResult();if(tiles.Count>=24)tiles.Clear();tiles[key]=values;Downloaded|=before!=owner.NetworkCount;
                }
                var h=values[b%n*n+a%n];return float.IsFinite(h)?h:null;
            }
            x*=n;y*=n;if(owner.Policy.Nearest)return Pixel((int)x,(int)y);
            x-=.5;y-=.5;var i=(int)Math.Floor(x);var j=(int)Math.Floor(y);
            var u=x-i;var v=y-j;
            double? Row(int k)=>u==0?Pixel(i,k):Pixel(i,k)*(1-u)+Pixel(i+1,k)*u;
            return v==0?Row(j):Row(j)*(1-v)+Row(j+1)*v;
        }
    }
}

