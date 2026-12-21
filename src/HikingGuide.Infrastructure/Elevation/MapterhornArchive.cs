using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
namespace HikingGuide.Infrastructure.Elevation;

// PMTiles v3, Mapterhorn Terrain only. Directory offsets are relative to their section.
public sealed partial class OnlineDem
{
    public sealed class Archive(OnlineDem engine)
    {
        const string Url="https://download.mapterhorn.com/planet.pmtiles";
        record Entry(long Id,long Run,int Length,long Offset);
        readonly Dictionary<long,Entry[]> directories=new();
        byte[]? header;
        EntityTagHeaderValue? version;
        long Value(int index)=>BitConverter.ToInt64(header!,index);

        HashSet<long>? wanted;
        long first;
        byte[] block=[];
        public Tile[] Plan(Tile[] tiles){
            wanted=tiles.Where(t=>!File.Exists(engine.PathOf(t,true))).Select(Number).ToHashSet();
            return tiles.OrderBy(Number).ToArray();
        }
        static long Number(Tile t){
            int n=1<<t.Z,x=t.X,y=t.Y;
            long code=((long)n*n-1)/3;
            for(int s=n>>1;s>0;s>>=1){
                int a=(x&s)==0?0:1,b=(y&s)==0?0:1;
                code+=(long)s*s*((3*a)^b);
                if(b==0){if(a!=0){x=s-1-x;y=s-1-y;}(x,y)=(y,x);}
            }
            return code;
        }
        async Task<byte[]> Range(long offset,int length,CancellationToken token){
            if(offset<0||length is <1 or >4194304)throw new InvalidDataException("区域包偏移或长度异常");
            using var link=CancellationTokenSource.CreateLinkedTokenSource(token,engine.epoch.Token);
            var ct=link.Token;
            await engine.slots.WaitAsync(ct);
            try{
                if(engine.Policy.Offline||engine.Policy.Mode==2||!engine.Policy.Map)throw new IOException("已暂停联网");
                if(engine.fail.GetValueOrDefault(Url)>DateTime.UtcNow)throw new IOException("区域包服务冷却中");
                using var req=new HttpRequestMessage(HttpMethod.Get,Url);
                req.Headers.Range=new RangeHeaderValue(offset,checked(offset+length-1));
                if(version!=null)req.Headers.IfMatch.Add(version);
                req.Headers.UserAgent.ParseAdd("EasyHiking/2.1.0 (+https://github.com/gyleslee/EasyHiking)");
                Interlocked.Increment(ref engine.NetworkCount);
                using var r=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
                if((int)r.StatusCode==429||r.Headers.RetryAfter!=null){
                    var retry=r.Headers.RetryAfter;
                    engine.fail[Url]=retry?.Date?.UtcDateTime??DateTime.UtcNow.Add(retry?.Delta??TimeSpan.FromMinutes(2));
                }
                var range=r.Content.Headers.ContentRange;
                if(r.StatusCode!=HttpStatusCode.PartialContent||range?.From!=offset||range.To!=offset+length-1||
                   r.Headers.CacheControl?.NoStore==true||version!=null&&!version.Equals(r.Headers.ETag))
                    throw new IOException($"区域包分段读取失败 HTTP {(int)r.StatusCode}，请稍后重试");
                version??=r.Headers.ETag;
                link.CancelAfter(TimeSpan.FromSeconds(30));
                var data=new byte[length];
                using var stream=await r.Content.ReadAsStreamAsync(ct);await stream.ReadExactlyAsync(data,ct);
                return data;
            }finally{engine.slots.Release();}
        }
        static Entry[] Directory(byte[] data){
            using var zip=new GZipStream(new MemoryStream(data),CompressionMode.Decompress);
            using var reader=new BinaryReader(zip);
            int count=reader.Read7BitEncodedInt();
            if(count is <1 or >200000)throw new InvalidDataException();
            var items=new Entry[count];long id=0;
            for(int i=0;i<count;i++)items[i]=new(id=checked(id+reader.Read7BitEncodedInt64()),0,0,0);
            for(int i=0;i<count;i++)items[i]=items[i] with{Run=reader.Read7BitEncodedInt64()};
            for(int i=0;i<count;i++)items[i]=items[i] with{Length=reader.Read7BitEncodedInt()};
            for(int i=0;i<count;i++){
                long v=reader.Read7BitEncodedInt64();
                items[i]=items[i] with{Offset=v==0&&i>0?checked(items[i-1].Offset+items[i-1].Length):v-1};
            }
            return items;
        }
        public async Task Pin(Tile t,CancellationToken ct){
            if(t.Id!=Map||t.Z is <0 or >12)throw new ArgumentException();
            var file=engine.PathOf(t,true);
            if(File.Exists(file))try{engine.decode(await File.ReadAllBytesAsync(file,ct),512);return;}catch(InvalidDataException){}
            if(header==null){
                var h=await Range(0,16384,ct);
                if(!h.AsSpan(0,8).SequenceEqual("PMTiles\u0003"u8)||h[97]!=2||h[98]!=1||h[99]!=4)throw new InvalidDataException("官方区域包格式已变化");
                var off=checked((int)BitConverter.ToInt64(h,8));var len=checked((int)BitConverter.ToInt64(h,16));
                directories[off]=Directory(h.AsSpan(off,len).ToArray());header=h;
            }
            var number=Number(t);var entries=directories[Value(8)];
            for(int i=0;i<4;i++){
                int pos=Array.FindLastIndex(entries,v=>v.Id<=number);
                if(pos<0)break;
                var e=entries[pos];
                if(e.Run==0){
                    var off=checked(Value(40)+e.Offset);
                    if(!directories.TryGetValue(off,out var found))directories[off]=found=Directory(await Range(off,e.Length,ct));
                    entries=found;continue;
                }
                if(number-e.Id>=e.Run)break;
                // Merge only contiguous payloads belonging to this job, never entire directories.
                var offset=checked(Value(56)+e.Offset);
                if(offset<first||checked(offset+e.Length)>first+block.Length){
                    int length=e.Length;
                    for(int j=pos+1;j<entries.Length;j++){
                        var next=entries[j];
                        if(next.Run==0||wanted?.Contains(next.Id)!=true||next.Offset!=e.Offset+length||
                           next.Length<=0||next.Length>2097152-length)break;
                        length+=next.Length;
                    }
                    var data=await Range(offset,length,ct);
                    first=offset;block=data;
                }
                var bytes=block.AsSpan(checked((int)(offset-first)),e.Length).ToArray();
                engine.decode(bytes,512);ct.ThrowIfCancellationRequested();Write(file,bytes);lock(engine.memory)engine.memory.Remove(engine.PathOf(t,false));return;
            }
            throw new IOException("区域包无对应瓦片");
        }
    }
}
