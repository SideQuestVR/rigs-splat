using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace RigsV6
{
    // Workers own all I/O and decompression: one, or several that fetch the pages of a spatial
    // scan from a server. Unity only publishes completed poses and uploads complete detail pages.
    // Missing geometry draws the resident proxy.
    internal sealed class RigsStream : IDisposable
    {
        const int PoseLimit=10, BoundsLimit=5, Ahead=3;
        public const int PageSize=2048;
        readonly object gate=new object();
        readonly CancellationTokenSource stop=new CancellationTokenSource();
        readonly AutoResetEvent wake=new AutoResetEvent(false);
        readonly string url,folder,localPath;
        readonly int simulation,movieBudget;
        readonly byte[] embedded;
        readonly bool fullCache;
        readonly int capacity;
        readonly bool dense;
        readonly LinkedList<int> poses=new LinkedList<int>(),bounds=new LinkedList<int>();
        readonly Queue<(int id,uint[] rows)> uploads=new Queue<(int,uint[])>();
        readonly List<int> wanted=new List<int>();
        int[] scores,slotOf,occupant;
        bool[] queued,needed;
        uint[] table;
        int target,present,stamp;
        bool feedback;
        volatile bool closed;
        public volatile bool ready;
        public volatile Exception failure;
        public RigsClip clip;
        public int Slots=>clip!=null&&clip.IsStatic?0:capacity;
        public int Current=>present;
        public int Evictions,Loads;
        public int Resident=>Loads-Evictions;
        public long InitialBytes,PeakBytes;
        public RangeSource Source{get;private set;}
        public int Missing{
            get{lock(gate){int n=0;foreach(int p in wanted)if(slotOf[p]<0)n++;return n;}}
        }
        public RigsStream(string address,string path,bool fine,int slots,string localFile=null,int networkProfile=0,
            byte[] bytes=null,int movie=int.MaxValue,bool cache=true)
        {
            embedded=bytes;movieBudget=movie;fullCache=cache;
            simulation=networkProfile;
            localPath=localFile;
            url=address;folder=path;dense=fine;capacity=fine?Mathf.Clamp(slots,1,160):0;
            new Thread(Run){Name="RIGS range decoder",IsBackground=true}.Start();
        }
        // Four reusable frame slots. An I/O stall holds the last complete pose.
        readonly Queue<(int index,byte[] data)> movies=new Queue<(int,byte[])>();
        readonly Queue<byte[]> spare=new Queue<byte[]>();
        int next,run,jump=-1;
        void ReadMovie(RangeSource source){
            int size=clip.info.count*12;
            for(int i=0;i<4;i++)spare.Enqueue(new byte[size]);
            next=1%clip.info.frames;
            PeakBytes=5L*size;InitialBytes=source.Bytes;ready=true;
            while(!closed){
                byte[] data=null;
                int index=0,part=0;
                lock(gate){
                    if(spare.Count>0){
                        data=spare.Dequeue();
                        index=next;part=run;next=(next+1)%clip.info.frames;
                    }
                }
                if(data==null){wake.WaitOne();continue;}
                source.Read(clip.frameOffset+size*index,size,data);
                lock(gate){if(part==run)movies.Enqueue((index,data));else spare.Enqueue(data);}
            }
        }
        // A request that reports an error while it is cancelled must not keep the rest from stopping.
        void Halt(){try{stop.Cancel();}catch(AggregateException){}}
        // A local file is read by this worker alone. Pages from a server are fetched several at a time.
        void ReadPages(RangeSource source){
            using var more=new AutoResetEvent(false);
            var helpers=new Thread[source.Local?0:RangeSource.Parallel-1];
            void Help(){
                byte[] buffer=Array.Empty<byte>();
                try{while(!stop.IsCancellationRequested)if(!clip.spatial.DecodeNext(source,ref buffer,more))more.WaitOne(250);}
                catch(Exception e){
                    // The first failure ends the stream. What the others report then is only that it stopped.
                    lock(helpers)if(!stop.IsCancellationRequested){failure=e;Halt();}
                }
                more.Set(); // the next helper sees the stop too
            }
            for(int i=0;i<helpers.Length;i++){
                helpers[i]=new Thread(Help){Name="RIGS range reader",IsBackground=true};helpers[i].Start();
            }
            try{
                byte[] buffer=Array.Empty<byte>();
                while(!closed&&failure==null)if(!clip.spatial.DecodeNext(source,ref buffer,more))wake.WaitOne(50);
            }
            catch(Exception e) when(helpers.Length>0){
                lock(helpers)if(!closed&&!stop.IsCancellationRequested)failure=e;
            }
            finally{
                if(helpers.Length>0){
                    lock(helpers)Halt();
                    more.Set();
                    foreach(var t in helpers)t.Join();
                }
            }
        }
        void Run(){
            try{
                using var source=embedded!=null?new RangeSource(embedded,stop.Token):new RangeSource(url,folder,stop.Token,localPath,simulation);
                Source=source;
                clip=RigsClip.Open(null,source,dense,movieBudget,fullCache);
                if(clip.animated!=null){
                    PeakBytes=2L*clip.animated.MaxWords*4;
                    clip.animated.ReadNext(source);InitialBytes=source.Bytes;ready=true;
                    while(!closed)if(!clip.animated.ReadNext(source))wake.WaitOne();
                    return;
                }
                if(clip.Movie){ReadMovie(source);return;}
                if(clip.spatial!=null){
                    InitialBytes=source.Bytes;
                    ready=true;
                    ReadPages(source);
                    return;
                }
                if(clip.IsStatic){
                    InitialBytes=source.Bytes;
                    PeakBytes=clip.Groups*32;
                    ready=true;
                    wake.WaitOne();
                    return;
                }
                table=clip.clusters;
                int pages=(clip.Groups+15)/16;
                scores=new int[pages];queued=new bool[pages];needed=new bool[pages];
                slotOf=new int[pages];occupant=new int[capacity];
                Array.Fill(occupant,-1);Array.Fill(slotOf,-1);
                for(int g=0;g<clip.Groups;g++)table[g*4+2]=uint.MaxValue;
                Load(0);InitialBytes=source.Bytes;ready=true;
                while(!closed){
                    int t;
                    lock(gate)t=target;
                    for(int i=0;i<=Ahead && !closed;i++){
                        lock(gate)if(t!=target)break;
                        Load((t+i)%clip.info.frames);
                    }
                    int page=-1;
                    lock(gate){
                        if(t!=target)continue;
                        if(uploads.Count<5)foreach(int id in wanted)if(!queued[id]&&slotOf[id]<0){
                            page=id;queued[id]=true;break;
                        }
                    }
                    if(page<0){wake.WaitOne();continue;}
                    var rows=clip.pages.Detail(page,table);
                    lock(gate){uploads.Enqueue((page,rows));Measure();}
                }
            }catch(Exception e){if(!closed)failure=e;}
            finally{lock(gate){wake.Dispose();stop.Dispose();}}
        }
        static void Touch(LinkedList<int> list,int t){
            var node=list.Find(t);
            if(node!=null){list.Remove(node);list.AddLast(node);}else list.AddLast(t);
        }
        void Load(int t){
            int span=clip.info.span,l=t/span*span,r=Math.Min(clip.info.frames-1,l+span);
            if(clip.poses[t]!=null)Touch(poses,t);
            else if(l==t||r==t)Ensure(t,-1,-1);
            else{
                Ensure(l,-1,-1);Ensure(r,-1,-1);
                while(true){
                    int mid=(l+r)/2;
                    Ensure(mid,l,r);
                    if(mid==t)break;
                    if(mid<t)l=mid;else r=mid;
                }
            }
            if(clip.bounds[t]==null)clip.pages.Bounds(t);
            lock(gate){
                Touch(bounds,t);Measure();
                Trim(bounds,BoundsLimit,true);
                Trim(poses,PoseLimit,false);
                Measure();
            }
        }
        void Ensure(int t,int l,int r){
            if(clip.poses[t]==null)clip.pages.Pose(t,l,r);
            Touch(poses,t);
        }
        // Keep the frame currently referenced by the graphics queue and look-ahead
        // frames pinned. Prediction ancestors may be recovered from the spool.
        void Trim(LinkedList<int> list,int limit,bool boxes){
            while(list.Count>limit){
                int f=list.First.Value;list.RemoveFirst();
                if(f==present||(f-target+clip.info.frames)%clip.info.frames<=Ahead){list.AddLast(f);continue;}
                if(boxes)clip.bounds[f]=null;else clip.poses[f]=null;
            }
        }
        void Measure(){
            long bytes=0;
            foreach(var p in clip.poses)if(p!=null)bytes+=p.Length*4;
            foreach(var b in clip.bounds)if(b!=null)bytes+=b.Length*16;
            foreach(var x in uploads)bytes+=x.rows.Length*4;
            PeakBytes=Math.Max(PeakBytes,bytes+clip.pages.parent.Length+table.Length*4);
        }
        public bool Show(int frame){
            if(clip.animated!=null){
                bool shown=clip.animated.Show(frame);
                if(shown)present=frame;
                lock(gate)if(!closed&&failure==null)wake.Set();
                return shown;
            }
            if(clip.Movie){
                lock(gate){
                    target=frame;
                    // Read ahead again from a seek target beyond the four waiting frames.
                    if(jump>=0?jump!=frame:(frame-present+clip.info.frames)%clip.info.frames>4){
                        while(movies.Count>0)spare.Enqueue(movies.Dequeue().data);
                        next=jump=frame;run++;
                        if(!closed&&failure==null)wake.Set();
                    }
                    return present==frame;
                }
            }
            if(clip.IsStatic)return frame==0;
            lock(gate){
                if(target!=frame){target=frame;wake.Set();}
                if(clip.poses[frame]==null||!bounds.Contains(frame))return false;
                present=frame;return true;
            }
        }
        // Each cut reports exactly which clusters would use tier five with unlimited residency.
        // Keep the most used pages pinned, including when demand exceeds the slot count.
        public void Plan(uint[] cut){
            if(closed||!dense||failure!=null||clip.IsStatic)return;
            lock(gate){
                Array.Clear(scores,0,scores.Length);wanted.Clear();
                for(int g=0;g<clip.Groups;g++)if(cut[4*g]!=0)scores[g/16]++;
                for(int i=0;i<scores.Length;i++)if(scores[i]>0)wanted.Add(i);
                wanted.Sort((a,b)=>scores[b]!=scores[a]?scores[b]-scores[a]:a-b);
                if(wanted.Count>capacity)wanted.RemoveRange(capacity,wanted.Count-capacity);
                Array.Clear(needed,0,needed.Length);
                foreach(int id in wanted)needed[id]=true;
                wake.Set();
            }
        }
        public void Feedback(RigsGpu gpu){
            if(!dense||clip.IsStatic||closed||feedback||failure!=null||++stamp%4!=0)return;
            feedback=true;
            AsyncGPUReadback.Request(gpu.cut,req=>{
                feedback=false;
                if(!closed&&!req.hasError)Plan(req.GetData<uint>().ToArray());
            });
        }
        public void Upload(RigsGpu gpu){
            if(clip.animated!=null){
                if(clip.animated.Upload())lock(gate)if(!closed&&failure==null)wake.Set();
                return;
            }
            if(clip.Movie){
                lock(gate){
                    if(target==present||movies.Count==0||failure!=null)return;
                    var shown=movies.Dequeue();
                    gpu.PutMovie(shown.data);
                    present=shown.index;
                    if(present==jump)jump=-1;
                    spare.Enqueue(shown.data);
                    wake.Set();
                }
                return;
            }
            if(clip.spatial!=null){
                if(clip.spatial.Publish(gpu))wake.Set();
                return;
            }
            if(!dense||clip.IsStatic||failure!=null)return;
            bool changed=false;
            lock(gate){
                for(int n=0;n<4&&uploads.Count!=0;n++){
                    var (id,rows)=uploads.Dequeue();queued[id]=false;
                    if(!needed[id]||slotOf[id]>=0)continue;
                    int slot=Array.IndexOf(occupant,-1);
                    if(slot<0){
                        slot=Array.FindIndex(occupant,p=>!needed[p]);
                        int old=occupant[slot];slotOf[old]=-1;Evictions++;
                        Map(old,-1);
                    }
                    occupant[slot]=id;slotOf[id]=slot;
                    int start=clip.info.count*5/4+slot*PageSize;
                    gpu.PutPage(start,rows);
                    Map(id,start);changed=true;Loads++;
                }
                if(changed){gpu.PutTable(table);wake.Set();}
            }
        }
        void Map(int page,int start){
            for(int g=page*16;g<Math.Min(clip.Groups,page*16+16);g++){
                table[g*4+2]=start<0?uint.MaxValue:(uint)start;
                if(start>=0)start+=(int)table[g*4+3];
            }
        }
        public void Dispose(){
            lock(gate){
                if(closed)return;
                closed=true;
                if(failure==null){stop.Cancel();wake.Set();}
            }
        }
    }
}
