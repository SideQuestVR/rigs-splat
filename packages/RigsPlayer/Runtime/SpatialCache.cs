using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace RigsV6
{
    /// <summary>How a spatial scan spends its detail. The splat count stays the same.</summary>
    public enum DetailPriority
    {
        /// <summary>Near surfaces and the view center first.</summary>
        Balanced,
        /// <summary>Refine surfaces further away and accept softer close surfaces.</summary>
        Range,
        /// <summary>Refine towards the edges of the view and accept a softer center.</summary>
        Fov
    }
    // One world-space cell has one active representation. Level zero is pinned.
    // The main thread owns GPU mappings. The stream's workers only fetch and inflate pages.
    internal sealed class SpatialCache
    {
        readonly RigsClip.Header h;
        readonly int capacity,cells,baseCount,blockCount;
        readonly long[] start;
        readonly int[] coarse,desired,lastUse;
        readonly float[] priority;
        // Past the reach of the middle levels a cell only has its first two levels to choose from.
        // Those cells are planned with a fixed budget, so head motion does not switch them back and forth.
        const float Far=10f;
        readonly bool[] distant;
        readonly int[] steady;
        bool far; // any distant cell in view
        // Plans run every few frames. Cells that a turn brings into view until the next one enter early.
        const float LeadFrames=7,MaxLead=25;
        Quaternion spin=Quaternion.identity; // head turn per frame
        // Chunks for the place the head will reach this many frames from now load ahead of time.
        const float FetchFrames=40,MaxTravel=4f;
        const int Fetches=48,Next=8,Spare=1024,Idle=16,Rest=60;
        bool remote; // over a network, fetching ahead stays modest to save data
        Vector3 drift; // head travel per frame, in scan units
        readonly bool[] busy;
        readonly int[][] slots;
        readonly uint[] map;
        readonly object gate=new object();
        readonly Queue<(int id,uint[] rows)> uploads=new Queue<(int,uint[])>();
        readonly List<int> candidates=new List<int>(),requests=new List<int>();
        readonly Stack<int> free=new Stack<int>();
        readonly Vector3[] centers,extents,focus;
        readonly Vector3[] wideCenters,wideExtents; // including the size of the splats
        int tick,step,lastLimit;
        Vector3 lastForward,lastEye;
        bool focused;
        internal bool Motion,NearPriority;
        internal int DepthBits=13;
        internal bool Steady,Detail,Balanced,FocusDetail;
        internal void EnableFocusDetail(){
            EnableSteady();
            Detail=FocusDetail=true;
        }
        internal int Mid,Close;
        readonly int leaf;
        internal bool FinePages=>h.tiers[h.levels-1]==4;
        // Detail class of a level. Extra levels share the rules of the class they sit in.
        int Tier(int id)=>h.tiers[id/cells];
        internal float Stagger,Core;
        internal bool Flow,Silk;
        internal void EnableSilk(){
            EnableFlow();
            Silk=true;
        }
        // Sparse near-depth estimate. Only influence refinement, never hide geometry.
        const int Grid=22;
        readonly float[] ranges=new float[Grid*Grid];
        void ProjectSurfaces(Matrix4x4 vp){
            Array.Fill(ranges,float.PositiveInfinity);
            for(int i=0;i<(FinePages?cells-1:cells);i++){
                var p=focus[i];
                var v=vp*new Vector4(p.x,p.y,p.z,1);
                if(v.w<=.05f||Mathf.Abs(v.x)>v.w*1.25f||Mathf.Abs(v.y)>v.w*1.25f)continue;
                int x=Mathf.FloorToInt(Grid*.5f*(1+v.x/v.w));
                int y=Mathf.FloorToInt(Grid*.5f*(1+v.y/v.w));
                int radius=Mathf.Clamp((int)(Grid*.19f*h.boxes[10*i+9]/v.w),0,3);
                for(int j=Math.Max(0,y-radius);j<=Math.Min(Grid-1,y+radius);j++)
                    for(int k=Math.Max(0,x-radius);k<=Math.Min(Grid-1,x+radius);k++)
                        ranges[j*Grid+k]=Math.Min(ranges[j*Grid+k],v.w);
            }
        }
        float Coverage(Vector4 v,float span){
            if(v.w<.01f)return .08f;
            float x=Grid*.5f*(1+v.x/v.w)-.5f,y=Grid*.5f*(1+v.y/v.w)-.5f;
            int a=Mathf.FloorToInt(x),b=Mathf.FloorToInt(y);
            float Sample(int u,int t){
                float z=ranges[Mathf.Clamp(t,0,Grid-1)*Grid+Mathf.Clamp(u,0,Grid-1)];
                return Mathf.Clamp01((v.w-1.10f*z-.38f*span)/(.25f*v.w));
            }
            float cover=Mathf.Lerp(Mathf.Lerp(Sample(a,b),Sample(a+1,b),x-a),Mathf.Lerp(Sample(a,b+1),Sample(a+1,b+1),x-a),y-b);
            return 1f-.93f*cover;
        }
        internal void EnableFlow(){
            EnableSteady();
            // Four-level scans use their own leaf thresholds in Plan.
            Detail=Flow=true;
        }
        internal void EnableSteady(bool crisp=false,bool stagger=false){
            Smooth=Soft=Near=Surface=Efficient=Steady=true;
            DepthBits=20;
            Stagger=stagger?.085f:0;
            Core=crisp?.40f:0;
        }
        readonly bool[] fastFade;
        bool fastActive;
        internal bool Surface,Efficient,Near,Soft,Smooth;
        internal int Interrupted,Deferred;
        // A small reserve lets a replacement enter before releasing its parent.
        const int Reserve=1024;
        internal int OffscreenLoads,PrefetchHits,DetailEntries,ReadyEntries;
        readonly bool[] warm,preloaded;
        readonly List<int> fringe=new List<int>();
        Vector3 priorForward;
        // Distances are in the scan's coordinates. Use the robust cell span so
        // sky outliers in a conservative culling box cannot unlock a leaf.
        static float Distance(float range,float span)=>Mathf.Max(0,range-Mathf.Min(.5f*span,1.25f));
        internal bool Adaptive{get;private set;}
        internal int Stride=>9+(h.rest+1)/2;
        int storageBlocks;
        readonly int[] uses;
        readonly float[] roots; // square root of the splats of every chunk
        internal int Reloads,Accesses;
        internal int TierBudget=>allowed;
        // Splats on display, fades included. Small is what every device can draw; all other limits follow the ceiling.
        internal const int Small=62500;
        int most=Small,ceiling=Small,cap=Small;
        internal int Capacity=>Adaptive?cap:capacity;
        internal int Most=>Adaptive?most:capacity; // what the buffers hold
        internal int Ceiling{
            get=>ceiling;
            // A lower ceiling takes effect once the outgoing splats have faded.
            set{ceiling=Mathf.Clamp(value,Small,most);cap=Math.Max(cap,ceiling);}
        }
        int PlanCap=>Adaptive?ceiling:capacity;
        // A larger budget takes the finer levels further away, and to surfaces that cover fewer pixels.
        internal float Reach=>Adaptive?Mathf.Sqrt(ceiling/(float)Small):1;
        int Calm=>Adaptive?ceiling/25*24:60000; // a budget below this means motion or missed frames
        internal void EnableResidency(int splats=Small){
            if(Adaptive)return;
            if(Loads!=0||capacity<Small)throw new InvalidOperationException("Enable residency on a fresh dense clip");
            Adaptive=true;most=Mathf.Clamp(splats,Small,(blockCount-cells)*64);
            // Spend the saved draw and radix scratch space on extra cached detail.
            // Each remaining 64-record block costs 256*Stride bytes.
            int extra=(capacity-Small)*80/(256*Stride)+(most-Small)/64*(most>200000?3:2);
            for(int j=storageBlocks+extra-1;j>=storageBlocks;j--)free.Push(j);
            storageBlocks+=extra;
        }
#if UNITY_EDITOR
        // One row per displayed, refined cell: distance in scan units, angle off the view axis, level, splats.
        internal void Describe(Vector3 eye,Vector3 forward,Action<float,float,int,int> row){
            for(int i=0;i<(FinePages?cells-1:cells);i++){
                int id=current[i];
                if(id<cells)continue;
                var delta=focus[i]-eye;
                row(delta.magnitude,Vector3.Angle(delta,forward),id/cells,h.counts[id]);
            }
        }
#endif
        internal float Clock=>ReplayTime>=0?ReplayTime:Time.unscaledTime;
        internal float ReplayTime=-1;
        internal int Switches,Blends,Peak,Mapped,Entered,Exited;
        internal bool FreezeFrustum,NoGpuCull;
        int[] current,prior,planned;
        readonly int[] fadeReserved,resolved;
        readonly List<int> transitions=new List<int>();
        float[] since;
        int allowed;
        bool fading;
        internal bool Focused{
            get=>focused;
            set{if(value!=focused){focused=value;lastLimit=-1;}}
        }
        bool dirty,observed;
        RigsGpu.Request pending;
        public int Loads,Evictions,Resident,Original,Selected,Missing;
        public long QueuePeak;
        public int Words=>(baseCount+storageBlocks*64)*Stride;
        static void Check(bool ok){if(!ok)throw new InvalidDataException("Invalid RGS6 spatial directory");}
        public static RigsClip Open(RigsClip.Header h,RangeSource source,long offset,long length,bool quality){
            if(source==null)throw new NotSupportedException("Open spatial files through the range server");
            if(h.levels==0)h.levels=4;
            if(h.tiers==null||h.tiers.Length==0){h.tiers=new int[Mathf.Clamp(h.levels,0,15)];for(int l=0;l<h.tiers.Length;l++)h.tiers[l]=l;}
            Check(h.levels>=4&&h.levels<=15&&h.tiers.Length==h.levels&&h.tiers[0]==0&&(h.tiers[h.levels-1]==3||h.tiers[h.levels-1]==4)&&h.cells>=64&&h.cells<=16384&&(h.rest==45||h.rest==24)&&h.sourceCount>=750000&&h.sourceCount<=h.cells*8192&&h.space=="PLY"&&RigsQuant.Known(h.codec)
                &&h.frames==1&&h.fps==1&&h.radius>0&&float.IsFinite(h.radius)
                &&h.center?.Length==3&&Array.TrueForAll(h.center,float.IsFinite)
                &&h.sizes?.Length==1+(h.levels-1)*h.cells&&h.counts?.Length==h.levels*h.cells&&h.boxes?.Length==10*h.cells
                &&Array.TrueForAll(h.boxes,float.IsFinite));
            RigsQuant.Prepare(h);
            var cache=new SpatialCache(h,offset,length,quality){remote=!source.Local};
            byte[] packed=Array.Empty<byte>();
            var first=cache.Decode(source,0,cache.baseCount,ref packed);
            var records=new uint[cache.baseCount*cache.Stride];Array.Copy(first,records,records.Length);
            ArrayPool<uint>.Shared.Return(first);
            cache.Grow(records);
            var boxes=new Vector4[2*cache.map.Length/4];
            for(int i=0;i<h.cells;i++){
                boxes[2*i]=cache.wideCenters[i]-cache.wideExtents[i];
                boxes[2*i+1]=cache.wideCenters[i]+cache.wideExtents[i];
            }
            h.count=cache.map.Length/4*64;h.vertices=1;h.atlas=new[]{1,1,1};
            return new RigsClip{info=h,spatial=cache,dense=quality,
                records=records,clusters=cache.map,
                bounds=new[]{boxes},atlas=new byte[3]};
        }
        SpatialCache(RigsClip.Header header,long offset,long length,bool quality){
            h=header;cells=h.cells;capacity=quality?200000:50000;
            int display=capacity;
#if !UNITY_ANDROID || UNITY_EDITOR
            if(quality)display=400000;
#endif
            start=new long[h.sizes.Length];
            for(int j=0;j<start.Length;j++){
                int size=h.sizes[j];Check(size>=6&&size<8000000&&offset<=length-size);
                start[j]=offset;offset+=size;
            }
            Check(offset==length);
            distant=new bool[cells];steady=new int[cells];coarse=new int[cells];desired=new int[cells];
            centers=new Vector3[cells];extents=new Vector3[cells];wideCenters=new Vector3[cells];wideExtents=new Vector3[cells];focus=new Vector3[cells];
            leaf=(h.levels-1)*cells;
            int[] totals=new int[h.levels];
            for(int i=0;i<cells;i++){
                coarse[i]=totals[0];
                for(int l=0;l<h.levels;l++){
                    int n=h.counts[i+cells*l];Check(n>=0&&n<=8192);
                    totals[l]+=n;
                }
                Vector3 Read(int k)=>new Vector3(h.boxes[i*10+k],h.boxes[i*10+k+1],h.boxes[i*10+k+2]);
                var lo=Read(0);var hi=Read(3);
                centers[i]=(lo+hi)*.5f;extents[i]=(hi-lo)*.5f;focus[i]=Read(6);
                Check(extents[i].x>=0&&extents[i].y>=0&&extents[i].z>=0);
                desired[i]=i;
            }
            Check(totals[0]==50000&&totals[h.levels-1]==h.sourceCount);
            for(int l=1;l<h.levels;l++)Check(totals[l]>=totals[l-1]&&h.tiers[l]>=h.tiers[l-1]&&h.tiers[l]<=h.tiers[l-1]+1);
            baseCount=totals[0];
            // At most one partially filled block per cell is needed even at worst-case fragmentation.
            blockCount=(display+63)/64+cells;
            storageBlocks=Math.Min((capacity+63)/64+cells,(40400000/(4*Stride)-baseCount)/64);
            uses=new int[h.counts.Length];
            roots=Array.ConvertAll(h.counts,n=>Mathf.Sqrt(n));
            for(int j=storageBlocks-1;j>=0;j--)free.Push(j);
            map=new uint[blockCount*4];slots=new int[h.counts.Length][];
            warm=new bool[slots.Length];preloaded=new bool[slots.Length];busy=new bool[slots.Length];lastUse=new int[slots.Length];place=new int[slots.Length];barred=new int[slots.Length];priority=new float[slots.Length];
            fastFade=new bool[cells];fadeReserved=new int[cells];resolved=new int[cells];current=new int[cells];prior=new int[cells];since=new float[cells];planned=new int[cells];
            Array.Fill(prior,-1);Array.Fill(current,-1);
            Map();
        }
        // The stored boxes hold splat centers. Sky and tree splats can reach 20 degrees further, and
        // would vanish in one frame while still in view. Level zero is the widest, so it sets the reach.
        void Grow(uint[] rows){
            for(int i=0;i<cells;i++){
                var lo=centers[i]-extents[i];var hi=centers[i]+extents[i];
                for(int n=0;n<h.counts[i];n++){
                    int d=(coarse[i]+n)*Stride;
                    float F(int k)=>BitConverter.Int32BitsToSingle(unchecked((int)rows[d+k]));
                    float H(int k)=>Mathf.HalfToFloat((ushort)(rows[d+(k>>1)]>>(16*(k&1))));
                    float Q(int k)=>(short)(rows[d+3+(k>>1)]>>(16*(k&1)))/32767f;
                    float w=Q(0),x=Q(1),y=Q(2),z=Q(3),size=w*w+x*x+y*y+z*z;
                    // Same cutoff as the vertex shader.
                    float radius=1.04f*Mathf.Min(2.18f,Mathf.Sqrt(2.29f*Mathf.Log(Mathf.Max(1,H(13)*60))));
                    if(!(radius>0&&size>.5f))continue;
                    float s=2/size,a=radius*Mathf.Exp(H(10)),b=radius*Mathf.Exp(H(11)),c=radius*Mathf.Exp(H(12));
                    float Reach(float u,float v,float t)=>Mathf.Sqrt(u*u*a*a+v*v*b*b+t*t*c*c);
                    var reach=new Vector3(
                        Reach(1-s*(y*y+z*z),s*(x*y-z*w),s*(x*z+y*w)),
                        Reach(s*(x*y+z*w),1-s*(x*x+z*z),s*(y*z-x*w)),
                        Reach(s*(x*z-y*w),s*(y*z+x*w),1-s*(x*x+y*y)));
                    if(!float.IsFinite(reach.x+reach.y+reach.z))continue;
                    var p=new Vector3(F(0),F(1),F(2));
                    lo=Vector3.Min(lo,p-reach);hi=Vector3.Max(hi,p+reach);
                }
                wideCenters[i]=(lo+hi)*.5f;wideExtents[i]=(hi-lo)*.5f;
            }
        }
        // Workers fetch at the same time and decode in turn, so one unpacking buffer is enough.
        readonly object unpacking=new object();
        byte[] planes=Array.Empty<byte>(),scratch=Array.Empty<byte>();
        static void Fit(ref byte[] buffer,int size){if(buffer.Length<size)buffer=new byte[Math.Max(size,2*buffer.Length)];}
        // The result may be longer than the records. Give it back to the shared pool after use.
        uint[] Decode(RangeSource source,int block,int n,ref byte[] packed){
            int size=h.sizes[block];
            Fit(ref packed,size);
            source.Read(start[block],size,packed,true);
            lock(unpacking)return Unpack(packed,size,n);
        }
        uint[] Unpack(byte[] packed,int size,int n){
            bool compact=RigsQuant.Compact(h.codec);
            int length=compact?RigsQuant.Length(h,n):n*Stride*4;
            Fit(ref planes,length);
            Check(packed[0]==0x78);
            using(var src=new MemoryStream(packed,2,size-6,false))
            using(var zip=new DeflateStream(src,CompressionMode.Decompress)){
                for(int at=0;at<length;){
                    int k=zip.Read(planes,at,length-at);Check(k>0);at+=k;
                }
                Check(zip.ReadByte()==-1);
            }
            uint sum=(uint)(packed[size-4]<<24|packed[size-3]<<16|packed[size-2]<<8|packed[size-1]);
            Check(Adler(new ReadOnlySpan<byte>(planes,0,length))==sum);
            var rows=ArrayPool<uint>.Shared.Rent(n*Stride);
            if(compact){
                try{RigsQuant.Unpack(planes,0,n,h.rest,rows,h.shared,h.entries);}catch{ArrayPool<uint>.Shared.Return(rows);throw;}
                return rows;
            }
            for(int k=0;k<Stride;k++){
                // Four byte planes make one word of every record.
                var a=new ReadOnlySpan<byte>(planes,4*k*n,n);var b=new ReadOnlySpan<byte>(planes,(4*k+1)*n,n);
                var c=new ReadOnlySpan<byte>(planes,(4*k+2)*n,n);var d=new ReadOnlySpan<byte>(planes,(4*k+3)*n,n);
                for(int i=0,at=k;i<a.Length;i++,at+=Stride)rows[at]=(uint)(a[i]|b[i]<<8|c[i]<<16|d[i]<<24);
            }
            return rows;
        }
        internal static uint Adler(ReadOnlySpan<byte> data){
            uint a=1,b=0;
            while(data.Length>0){
                // The longest run whose sums still fit in 32 bits.
                var part=data.Slice(0,Math.Min(5552,data.Length));
                for(int i=0;i<part.Length;i++){a+=part[i];b+=a;}
                a%=65521;b%=65521;data=data.Slice(part.Length);
            }
            return b<<16|a;
        }
        // Splats that this scan leaves to the other players of its scene. The limits of the buffers stay the same.
        int ceded;
        internal int Ceded{
            get=>ceded;
            set{if(value!=ceded){ceded=value;lastLimit=-1;}}
        }
        internal int Used=50000;  // splats of the last plan
        internal bool Full=true;  // it left out detail for lack of budget
        internal int Pinned; // splats of the cells in view at their first level, the least this scan can draw
        internal int FixedBudget; // 0 follows head motion and missed frames
        DetailPriority detailPriority;
        bool release;
        // Changes the order of refinements, never the limits. Balanced leaves every term unchanged.
        // Range and Fov were picked on PC from about 100 weightings, see QUEST-PRIORITY.md.
        internal struct Ranking
        {
            public float falloff; // 0 ranks by projected size, 1 ignores distance
            public float near;    // extra weight of close surfaces
            public float deep;    // weight of the finer levels against wider first-level coverage
            public float center;  // strength of the view center boost
            public int headroom;  // extra spare slots on fragmented cuts, for cells that enter as motion starts
            public float border;  // 0 fades from the center. Otherwise flat up to this multiple of the view border
            public static readonly Ranking Balanced=new Ranking{near=1,deep=1,center=1};
            public static readonly Ranking Range=new Ranking{falloff=.8f,near=.5f,deep=.3f,center=.5f,border=1.05f,headroom=1500};
            public static readonly Ranking Fov=new Ranking{near=1,deep=.25f,center=0,border=1.05f,headroom=1500};
        }
        Ranking rank=Ranking.Balanced;
        internal DetailPriority Priority{
            get=>detailPriority;
            set{
                if(value==detailPriority)return;
                detailPriority=value;
                Rank(value==DetailPriority.Range?Ranking.Range:value==DetailPriority.Fov?Ranking.Fov:Ranking.Balanced);
            }
        }
        internal void Rank(Ranking next){
            // Replan on the next update. Drop the bonus for active pages once,
            // otherwise the previous ranking would hold on to the budget.
            rank=next;lastLimit=-1;release=true;
        }
        int target=50000,goodFrames,restFrames,stressFrames;
        internal void ReportGpuPressure(){
            if(Adaptive)stressFrames=Math.Max(36,stressFrames);
        }
        Vector3 prevEye,prevGaze;
        float lastTime=-1;
        public void Observe(RigsGpu.Request r){
            if(Adaptive){
                var eye=(Vector3)((r.left.camera+r.right.camera)*.5f);
                var gaze=((Vector3)r.left.depth).normalized;
                float dt=Clock-lastTime;
                // Use angular velocity in radians/s and translation in tracking metres/s.
                float turn=(gaze-prevGaze).magnitude/Mathf.Max(.001f,dt);
                spin=prevGaze==Vector3.zero||dt<=0||dt>.2f?Quaternion.identity:
                    Quaternion.Slerp(spin,Quaternion.FromToRotation(prevGaze,gaze),.5f);
                drift=prevGaze==Vector3.zero||dt<=0||dt>.2f||(eye-prevEye).sqrMagnitude>1f?Vector3.zero:Vector3.Lerp(drift,eye-prevEye,.2f);
                float travel=(eye-prevEye).magnitude*r.left.camera.w/Mathf.Max(.001f,dt);
                if(FixedBudget>0)Ceiling=FixedBudget;
                if(cap>ceiling)cap=Math.Max(ceiling,Math.Min(cap,Selected+Reserve));
                bool late=dt>.0208f&&dt<.2f;
                bool fast=turn>1.3f||travel>1.4f;
                bool quiet=turn<.09f&&travel<.08f;
                // A stationary tier upgrade can request many small pages at once.
                // Keep draining them instead of abandoning the upgrade on the next frame.
                bool backlog=Missing>(Flow?30:15)&&!quiet;
                if(late||fast||backlog)stressFrames=Math.Max(stressFrames,late||backlog||turn>4?18:8);
                if(stressFrames>0)stressFrames--;
                restFrames=quiet?restFrames+1:0;
                int part=ceiling/250,wanted=part*(stressFrames>0?200:restFrames>32?250:turn>.85f||travel>1.12f?217:230);
                if(FixedBudget>0)target=Mathf.Clamp(FixedBudget,50000,ceiling);
                else if(target>wanted){target=wanted;goodFrames=0;}
                else if(target<wanted&&Missing<=3){
                    if(++goodFrames>=12){target=Math.Min(wanted,target+ceiling/25);goodFrames=0;}
                }else goodFrames=0;
                r.limit=target;lastTime=Clock;prevEye=eye;prevGaze=gaze;
            }
            pending=r;observed=true;
        }
        public void Plan(RigsGpu.Request r){
            tick++;candidates.Clear();fringe.Clear();
            int budget=Mathf.Clamp(r.limit,25000,Capacity);
            if(Adaptive)budget=Mathf.Clamp(budget,50000,ceiling);
            allowed=budget;
            if(Smooth){
                // Wide views can introduce hundreds of new cells on the very
                // first turn. Keep a larger margin when the cut is fragmented.
                int headroom=Reserve;
                if(Flow&&budget>PlanCap-3200){
                    int refined=0;
                    for(int i=0;i<cells;i++)if(desired[i]>=cells)refined++;
                    headroom=Mathf.Clamp(2*refined,Reserve,3200)+(int)(rank.headroom*Mathf.Clamp01((refined-800)/800f));
                    // Distant cells enter earlier, while the first fades of a turn still run.
                    if(far)headroom+=256;
                }
                budget=Math.Min(budget,PlanCap-headroom);
                if(Flow&&Adaptive){
                    // Give way quickly and take the room back slowly. A head at rest gets all of it at once.
                    room=allowed<Calm?Math.Max(0,Math.Max(room-100,Math.Min(Give,owed))):0;
                    budget=Math.Max(50000,budget-room);
                }
            }
            budget-=ceded;
            var eye=(Vector3)((r.left.camera+r.right.camera)*.5f);
            var forward=((Vector3)(r.left.depth+r.right.depth)).normalized;
            int used=0;far=false;
            Array.Copy(desired,planned,cells);
            var centerView=r.left.vp;
            if(Flow){
                // Both eyes share the same refinement budget and depth hints.
                for(int row=0;row<4;row++)centerView.SetRow(row,.5f*(r.left.vp.GetRow(row)+r.right.vp.GetRow(row)));
                ProjectSurfaces(centerView);
            }
            spin.ToAngleAxis(out float lead,out var pole);
            if(lead>180)lead-=360;
            lead=Mathf.Clamp(lead*LeadFrames,-MaxLead,MaxLead);
            bool ahead=Flow&&Adaptive&&Mathf.Abs(lead)>.5f;
            var nextView=centerView;
            if(ahead)nextView=centerView*Matrix4x4.Translate(eye)*Matrix4x4.Rotate(Quaternion.AngleAxis(-lead,pole))*Matrix4x4.Translate(-eye);
            bool fetch=Flow&&Adaptive;
            var soon=fetch?eye+Vector3.ClampMagnitude(drift*FetchFrames,MaxTravel):eye;
            var soonView=nextView*Matrix4x4.Translate(eye-soon);
            var turn=Vector3.ClampMagnitude(forward-priorForward,.25f);
            priorForward=forward;
            if(Near)Array.Clear(warm,0,warm.Length);
            // A cell on display leaves a little later than it enters.
            float enter=Smooth?1.025f:1.01f,leave=Smooth?1.065f:Motion?1.024f:1.01f;
            var leftIn=new SplatFrustum(r.left.vp,enter);var rightIn=new SplatFrustum(r.right.vp,enter);
            var leftOut=new SplatFrustum(r.left.vp,leave);var rightOut=new SplatFrustum(r.right.vp,leave);
            var nextIn=new SplatFrustum(nextView,enter);var nextOut=new SplatFrustum(nextView,leave);
            var leftWide=new SplatFrustum(r.left.vp,1.45f);var rightWide=new SplatFrustum(r.right.vp,1.45f);
            var soonWide=new SplatFrustum(soonView,1.2f);
            bool Seen(bool shown,in Vector3 m,in Vector3 s)=>shown?
                leftOut.Sees(m,s)||rightOut.Sees(m,s)||ahead&&nextOut.Sees(m,s):
                leftIn.Sees(m,s)||rightIn.Sees(m,s)||ahead&&nextIn.Sees(m,s);
            var counts=h.counts;bool fine=FinePages;
            float reach=Reach;
            for(int i=0;i<cells;i++){
                // Distant cells stay until their splats have left the view. Near ones would take
                // too much of the budget that way, and their finer levels reach less far.
                distant[i]=Flow&&Adaptive&&(focus[i]-eye).sqrMagnitude>Far*Far*reach*reach;
                bool wide=distant[i],shown=planned[i]>=0;
                ref readonly Vector3 mid=ref (wide?ref wideCenters[i]:ref centers[i]);ref readonly Vector3 half=ref (wide?ref wideExtents[i]:ref extents[i]);
                if(FreezeFrustum?!shown:!Seen(shown,mid,half)){
                    if(shown)Exited++;
                    desired[i]=-1;
                    // Outside BOTH eyes only. Rank the leading edge higher during a turn.
                    if(Near && h.counts[i+cells]>h.counts[i] &&
                       (leftWide.Sees(centers[i],extents[i])||rightWide.Sees(centers[i],extents[i])||fetch&&soonWide.Sees(mid,half))){
                        Vector3 v=focus[i]-soon;
                        float d=v.magnitude+.01f;
                        float proximity=Distance(d,h.boxes[10*i+9]);
                        float score=(1+3*Vector3.Dot(turn,v)/d)/(1+d);
                        for(int level=1;level<=(proximity<6*reach?2:1);level++){
                            int page=i+cells*level;
                            if(slots[page]!=null||h.counts[page]<=h.counts[i]||tick<barred[page])continue;
                            priority[page]=score/level;
                            fringe.Add(page);
                        }
                    }
                    continue;
                }
                if(!shown)Entered++;
                used+=h.counts[i];desired[i]=i;
                Vector3 delta=focus[i]-eye;
                float dist=delta.magnitude+.01f,z=Vector3.Dot(delta,forward);
                if(distant[i])far=true;
                var clip=r.left.vp*new Vector4(focus[i].x,focus[i].y,focus[i].z,1);
                float span=Mathf.Max(h.boxes[10*i+9],.01f);
                float edge=Mathf.Max(Mathf.Abs(clip.x),Mathf.Abs(clip.y))/Mathf.Max(.01f,clip.w);
                if(Smooth)edge=.88f*Mathf.Sqrt(clip.x*clip.x+clip.y*clip.y)/Mathf.Max(.01f,clip.w);
                float cut=edge*edge*edge*edge;
                if(rank.border>0)cut=Mathf.Pow(Mathf.Max(Mathf.Abs(clip.x),Mathf.Abs(clip.y))/(Mathf.Max(.01f,clip.w)*rank.border),8);
                float weight=Mathf.Sqrt(span)/(dist+.25f*span)/(1+cut);
                if(rank.falloff!=0)weight*=Mathf.Pow(dist+.25f*span,rank.falloff);
                if(Flow)weight*=Coverage(centerView*new Vector4(focus[i].x,focus[i].y,focus[i].z,1),span);
                if(focused){
                    // Score angular distance to the shared head axis, independent of resolution.
                    float tangent=Mathf.Sqrt(Mathf.Max(0,delta.sqrMagnitude-z*z))/Mathf.Max(.01f,z);
                    float u=Mathf.Max(0,tangent-Mathf.Min(.075f,.18f*span/dist))/.205f;
                    weight*=1f+rank.center*(Surface?1.1f:2.7f)/(1+u*u*u*u);
                }
                // Extra priority close to the eye, bounded so distant surfaces keep a share.
                if(NearPriority)weight*=1f+2.25f/(1f+dist*dist*.45f);
                if(z<0)weight*=.05f;
                // Terms shared by all levels of the cell.
                float range=Distance(dist,span),scale=r.left.focal/Mathf.Max(.01f,dist*r.left.camera.w);
                float off=0,near=0,axis=0,arm=0;
                if(Adaptive){
                    off=Mathf.Max(0,delta.sqrMagnitude-z*z)/Mathf.Max(.001f,z*z);
                    // Flatten both the center bonus and the edge penalty of the finer levels.
                    if(rank.center!=1)off=Mathf.Lerp(.03f,off,rank.center);
                }
                if(Detail){
                    // Only magnify near surfaces, with a continuous falloff
                    // to the wide-view ranking as the footprint shrinks.
                    float coverage=Mathf.Clamp01((6.5f-range)/4.5f);
                    near=coverage*coverage*(3f-2f*coverage)*rank.near;
                    float front=Mathf.Clamp01(z/dist);
                    axis=front*front;
                    if(rank.center!=1&&z>0)axis=Mathf.Lerp(.75f,axis,rank.center);
                    arm=Mathf.Clamp01((3.75f-dist)/2f);
                }
                int seen=planned[i],first=counts[i];
                for(int id=i+cells,level=1;id<counts.Length;id+=cells,level++){
                    if(counts[id]<=first)continue;
                    int tier=h.tiers[level];bool held=seen==id;
                    if(Near&&tier>=2){
                        float bound=tier>=3?2.8f:7.5f;
                        // Require enough projected error for a whole detail page.
                        // This prevents one dense rectangular leaf on a distant wall.
                        if(Smooth){
                            float pixels=span/roots[id-cells]*scale*reach;
                            if(fine){
                                // Reserve original splats for undersampled surfaces within arm's reach.
                                if(id>=leaf&&(dist>.72f*reach||pixels<(held?15f:19f)))continue;
                                bound=id>=leaf?.72f:tier>=3?3.5f:5.25f;
                                if(pixels<(held?5f:6.5f))continue;
                            }else{
                                if(pixels<(held?7f:9f))continue;
                                bound=tier>=3?2.2f:5.25f;
                            }
                        }
                        if(range>bound*reach*(held?1f:.90f))continue;
                    }
                    float bias=Motion?(held?1.24f:slots[id]!=null?1.035f:1f):
                        slots[id]!=null?(focused?1.12f:1.035f):1f;
                    if(Adaptive){
                        bool live=held&&!release;
                        bias=live?(Flow?4f:FocusDetail?4.25f:Steady?3f:Smooth?2.25f:1.75f):slots[id]!=null?1.15f:1f;
                        // Prefer leaf detail at the fixation point, avoid distant oversized pages.
                        if(tier>=2)bias*=rank.deep;
                        if(Surface&&h.rest==24){
                            // Reserve more intermediate coverage across the field instead of a few expensive leaves.
                            if(tier>=3)bias*=.53f+.95f/(1f+off*44f);
                            else if(tier>=2)bias*=.91f+.56f/(1f+off*22f);
                        }
                        else if(tier>=3)bias*=.79f+1.02f/(1f+off*32f);
                        else if(tier>=2)bias*=.96f+.67f/(1f+off*32f);
                    }
                    if(Detail){
                        if(tier>=2 && tier<3)bias*=1f+near*(1.9f+3.1f*axis);
                        if(tier>=3)bias*=1f+near*near*axis*axis*6.5f;
                        if(fine&&tier>=3)bias*=1+rank.near*arm*arm*(2.5f+2.5f*axis);
                    }
                    if(distant[i]&&held&&!release)bias*=2f;
                    priority[id]=weight/roots[id]*bias;
                    if(Balanced){
                        // Near a wall, edges of the image have almost the same
                        // projected sample spacing as its center. Rank by axial
                        // depth there instead of compounding several center boosts.
                        float blend=Mathf.Clamp01((4.8f-dist)/2.4f);
                        float area=Mathf.Clamp(span,.12f,1.3f);
                        if(z>0&&blend>0){
                            float depth=Mathf.Max(z,dist*.70f);
                            float resolution=area/roots[id];
                            float gain=id>=leaf?.85f:tier>=3?1.12f:tier>=2?1.08f:1;
                            float stable=held?1.45f:1;
                            float nearScore=resolution*gain*stable*8f/(depth+.12f)/(1+.18f*edge*edge);
                            priority[id]=Mathf.Lerp(priority[id],nearScore,blend*blend*(3f-2f*blend));
                        }
                    }
                    candidates.Add(id);
                }
            }
            release=false;Pinned=used;Full=false;
            Sort(candidates,priority);
            if(far){
                Array.Copy(desired,steady,cells);
                int plan=used,limit=Math.Min(PlanCap/125*108,PlanCap-3200)-ceded;
                foreach(int id in candidates){
                    int cell=id%cells,prev=steady[cell];
                    if(id<=prev)continue;
                    int extra=h.counts[id]-h.counts[prev];
                    if(plan+extra<=limit){steady[cell]=id;plan+=extra;}
                }
                foreach(int id in candidates){
                    int cell=id%cells,extra=h.counts[id]-h.counts[cell];
                    if(!distant[cell])continue;
                    if(steady[cell]==id&&used+extra<=budget){desired[cell]=id;used+=extra;}
                    else if(id>desired[cell])Full=true;
                }
            }
            foreach(int id in candidates){
                if(distant[id%cells])continue;
                int cell=id%cells,prev=desired[cell];
                if(id<=prev)continue;
                int extra=h.counts[id]-h.counts[prev];
                if(used+extra<=budget){desired[cell]=id;used+=extra;}
                else Full=true;
            }
            Used=used;
            // The worker only shares the list of requests.
            lock(gate){
                requests.Clear();
                foreach(int id in candidates)if(desired[id%cells]==id){
                    lastUse[id]=tick;
                    Accesses++;
                    if(planned[id%cells]<0){
                        DetailEntries++;
                        if(slots[id]!=null)ReadyEntries++;
                    }
                    if(preloaded[id]){PrefetchHits++;preloaded[id]=false;}
                    if(slots[id]==null)requests.Add(id);
                }
                Missing=requests.Count;
                if(fetch&&!remote){
                    // What just missed the budget is wanted next.
                    int near=0;
                    foreach(int id in candidates){
                        if(free.Count<=512||near==Next)break;
                        if(slots[id]!=null||desired[id%cells]>=id||tick<barred[id])continue;
                        warm[id]=true;requests.Add(id);near++;
                    }
                }
                if(Near&&fringe.Count!=0&&free.Count>256){
                    Sort(fringe,priority);
                    for(int j=0;j<Math.Min(fetch&&!remote?Fetches:Flow?18:32,fringe.Count);j++){
                        int page=fringe[j];
                        warm[page]=true;
                        requests.Add(page);
                    }
                }
            }
            if(!Motion)dirty=true;
            else for(int i=0;i<cells;i++)if(planned[i]!=desired[i]){dirty=true;break;}
        }
        public bool DecodeNext(RangeSource source)=>DecodeNext(source,ref scratch);
        // Fetches and decodes the most wanted page. Each worker brings its own buffer. Wakes another worker
        // through more, if given, so that as many as are useful end up at work.
        internal bool DecodeNext(RangeSource source,ref byte[] packed,AutoResetEvent more=null){
            int id=-1;
            lock(gate){
                if(uploads.Count>=MaxPages||queued>=2*FrameSplats)return false;
                foreach(int page in requests)if(!busy[page]&&slots[page]==null){
                    id=page;busy[id]=true;break;
                }
            }
            if(id<0)return false;
            more?.Set();
            var rows=Decode(source,1+id-cells,h.counts[id],ref packed);
            lock(gate){
                uploads.Enqueue((id,rows));queued+=h.counts[id];
                QueuePeak=Math.Max(4L*queued*Stride,QueuePeak);
            }
            return true;
        }
        // Small chunks cost little to copy, so a frame is limited by splats as well as by chunks.
        const int FrameSplats=4096,MaxPages=96;
        int queued; // splats in the upload queue
        // Chunks in memory. Finding one to drop must not visit every chunk of the scan.
        readonly List<int> resident=new List<int>();
        readonly int[] place,barred; // barred: no fetching ahead before this plan, the chunk was just dropped unused
        ulong[] order=new ulong[1024];
        readonly List<int> stale=new List<int>();
        int nextStale,trimmed;
        // Ascending order of these keys is descending value, then ascending id.
        static ulong Key(float value,int id){
            int bits=BitConverter.SingleToInt32Bits(value);
            uint up=bits<0?~(uint)bits:(uint)bits|0x80000000;
            return (ulong)~up<<32|(uint)id;
        }
        // Sorts without a comparison callback, which is slow on the headset.
        void Sort(List<int> ids,float[] values){
            int n=ids.Count;
            if(order.Length<n)order=new ulong[Math.Max(n,2*order.Length)];
            for(int i=0;i<n;i++)order[i]=Key(values[ids[i]],ids[i]);
            Array.Sort(order,0,n);
            for(int i=0;i<n;i++)ids[i]=(int)(uint)order[i];
        }
        // Ranks everything that may go, once per frame with evictions.
        void FindStale(){
            stale.Clear();nextStale=0;
            int n=0;
            if(order.Length<resident.Count)order=new ulong[Math.Max(resident.Count,2*order.Length)];
            foreach(int i in resident){
                int cell=i%cells;
                bool shown=current[cell]==i||prior[cell]==i;
                if(desired[cell]==i||Smooth&&shown)continue;
                float score=tick-lastUse[i];
                if(Adaptive){
                    // Protect displayed and fading pages, then favour frequently reused small pages.
                    if(shown)score-=100000;
                    score=(score+1)*Mathf.Sqrt(slots[i].Length)/(1+.55f*Math.Min(uses[i],6));
                }
                order[n++]=Key(score,i);
            }
            Array.Sort(order,0,n);
            for(int i=0;i<n;i++)stale.Add((int)(uint)order[i]);
        }
        void Drop(int id){
            foreach(int block in slots[id])free.Push(block);
            int at=place[id],last=resident[resident.Count-1];
            resident[at]=last;place[last]=at;resident.RemoveAt(resident.Count-1);
            preloaded[id]=false;slots[id]=null;Evictions++;Resident--;
        }
        readonly List<(int block,uint[] rows,int from,int count)> writes=new List<(int,uint[],int,int)>();
        uint[] staging=Array.Empty<uint>();
        void Upload(int id,uint[] rows){
            int blocks=(h.counts[id]+63)/64;
            while(free.Count<blocks){
                if(nextStale>=stale.Count){
                    FindStale();
                    if(stale.Count==0)throw new InvalidOperationException("Spatial cache overflow");
                }
                Drop(stale[nextStale++]);
            }
            var pages=slots[id]=new int[blocks];
            for(int k=0;k<blocks;k++){
                pages[k]=free.Pop();
                writes.Add((pages[k],rows,k*64,Math.Min(64,h.counts[id]-k*64)));
            }
            place[id]=resident.Count;resident.Add(id);
            if(uses[id]++>0)Reloads++;
            Resident++;Loads++;
            if(desired[id%cells]==id){Missing--;dirty=true;}
            else{OffscreenLoads++;preloaded[id]=true;lastUse[id]=tick;}
        }
        // One copy per run of neighbouring blocks instead of one per chunk.
        void Flush(RigsGpu gpu){
            if(writes.Count==0)return;
            writes.Sort((a,b)=>a.block-b.block);
            int size=64*Stride;
            if(staging.Length<writes.Count*size)staging=new uint[Math.Max(writes.Count*size,2*staging.Length)];
            for(int k=0;k<writes.Count;k++)Array.Copy(writes[k].rows,writes[k].from*Stride,staging,k*size,writes[k].count*Stride);
            for(int k=0;k<writes.Count;){
                int j=k+1;while(j<writes.Count&&writes[j].block==writes[j-1].block+1)j++;
                gpu.PutSpatial(baseCount+writes[k].block*64,staging,k*64,(j-k)*64);
                k=j;
            }
            writes.Clear();
        }
        void WriteBlocks(int id,int i,float stamp,ref int k){
            int n=h.counts[id];
            for(int j=0;j<n;j+=64){
                uint address=(uint)(id==i?coarse[i]+j:baseCount+64*slots[id][j/64]);
                // The pinned environment shell is already sized for full coverage.
                if(Near)address|=(uint)(i==cells-1?3:id/cells)<<28;
                map[k++]=address;
                map[k++]=(uint)Math.Min(64,n-j);map[k++]=(uint)i;
                map[k++]=unchecked((uint)BitConverter.SingleToInt32Bits(stamp));
            }
        }
        // Fitted levels look alike, so a slower fade hides the change. Finely divided scans
        // swap too many cells for that and would cut fades short.
        internal float Duration=>Flow?(h.fitted!=0&&!FinePages?.6f:.37f):FocusDetail?.485f:Steady?.31f+Stagger:Smooth?.285f:Surface?.165f:Adaptive?.138f:.096f;
        int Resolve(int i){
            int id=desired[i],old=current[i];
            if(id<0||slots[id]!=null)return id;
            if(Motion&&old>=cells&&slots[old]!=null&&h.counts[old]<=h.counts[id])return old;
            // A resident intermediate level avoids falling back all the way to the pinned proxy.
            if(Adaptive)for(int j=id-cells;j>=cells;j-=cells)
                if(slots[j]!=null&&h.counts[j]<=h.counts[id])return j;
            return i;
        }
        // Keep a complete representation on screen until both the replacement
        // and its entire fade fit. Retain the two sides even if a new plan lands.
        // Loaded detail that finds no room on display waits for other fades to end.
        // While some waits, the next plans leave up to Give splats of the budget to the fades.
        const int Give=4000,Guard=2000;
        int owed,room;
        void SmoothMap(bool useReserve=false){
            float now=Clock+1;
            int total=0,blocks=0;
            bool pressure=Steady&&allowed<Calm&&Selected>allowed-ceded+(Flow?1300:2400);
            float Life(int cell)=>Steady&&fastFade[cell]?(Flow?.205f:.108f):Duration;
            int kept=0;
            // Keep space for pinned proxies while a fast move expands the view.
            // Avoid spending that space on a ready detail page at the fringe.
            bool admitDetail=!Steady||Selected<=Capacity-ceded-4000;
            transitions.Clear();
            int Blocks(int id)=>(h.counts[id]+63)/64;
            for(int i=0;i<cells;i++){
                int next=resolved[i]=Resolve(i);
                if(next<0){prior[i]=current[i]=-1;continue;}
                int active=current[i],old=prior[i];
                if(active<0||active>=cells&&slots[active]==null){
                    // On first entry a resident page can be shown at full weight.
                    // Otherwise retain continuous coverage from the pinned parent.
                    current[i]=active=admitDetail&&planned[i]<0&&allowed<Calm?next:i;prior[i]=old=-1;
                }
                if(old>=0&&(now-since[i]>=Life(i)||old>=cells&&slots[old]==null))
                    prior[i]=old=-1;
                total+=h.counts[active];blocks+=Blocks(active);
                if(old>=0){total+=h.counts[old];blocks+=Blocks(old);}
                if(next!=active)transitions.Add(i);
            }
            // After a teleport the newly visible pinned proxies may use the
            // fade reserve. Free only what is required before admitting upgrades.
            // A few splats too many: cut the smallest fade that frees enough, so a large one does not jump.
            while(total>Capacity&&total<=Capacity+1000&&blocks<=blockCount){
                int best=-1;
                for(int i=0;i<cells;i++){
                    if(prior[i]<0)continue;
                    int n=h.counts[prior[i]],b=best<0?0:h.counts[prior[best]],excess=total-Capacity;
                    if(best<0||(n>=excess?b<excess||n<b:n>b))best=i;
                }
                if(best<0||h.counts[prior[best]]==0)break;
                total-=h.counts[prior[best]];blocks-=Blocks(prior[best]);prior[best]=-1;Interrupted++;
            }
            if(total>Capacity||blocks>blockCount){
                for(int i=0;i<cells&&(total>Capacity||blocks>blockCount);i++){
                    int old=prior[i];
                    if(old<0)continue;
                    total-=h.counts[old];blocks-=Blocks(old);prior[i]=-1;Interrupted++;
                }
            }
            transitions.Sort((a,b)=>{
                int da=h.counts[current[a]]-h.counts[resolved[a]];
                int db=h.counts[current[b]]-h.counts[resolved[b]];
                if(da>0||db>0)return db==da?a-b:db-da;
                int cmp=priority[resolved[b]].CompareTo(priority[resolved[a]]);
                return cmp!=0?cmp:a-b;
            });
            bool waiting=false;
            int entryMargin=Math.Min(1500,Math.Max(0,(Capacity-total)*3/4));
            foreach(int i in transitions){
                int active=current[i],next=resolved[i];
                if(total>Capacity||blocks>blockCount){
                    if(h.counts[next]>=h.counts[active])continue;
                    total+=h.counts[next]-h.counts[active];blocks+=Blocks(next)-Blocks(active);
                    current[i]=next;Switches++;continue;
                }
                int guard=allowed<Calm&&h.counts[next]>h.counts[active]?750:0;
                if(Steady&&allowed<Calm)guard=useReserve||h.counts[next]<h.counts[active]?0:1700;
                if(Flow&&allowed<Calm){
                    // A standing cut can already occupy 61k spots as motion starts.
                    // Even the reserve pass must leave room for newly visible base
                    // cells while the first downgrades finish fading.
                    guard=useReserve?entryMargin:Guard;
                }
                if(h.counts[next]>h.counts[active])guard+=ceded;
                if(prior[i]>=0||total+h.counts[next]>Capacity-guard||blocks+Blocks(next)>blockCount){
                    waiting=true;Deferred++;kept+=Math.Max(0,h.counts[next]-h.counts[active]);continue;
                }
                total+=h.counts[next];blocks+=Blocks(next);
                prior[i]=active;current[i]=next;since[i]=now;
                // When a turn starts near capacity, release outgoing pages
                // over several frames before the next strip enters the view.
                fastFade[i]=pressure&&h.counts[next]<h.counts[active];
                Switches++;Blends++;
            }
            owed=kept;
            // A requested cut always fits the cap. A teleport can require
            // discarding an old cut immediately, never exceeding the hard cap.
            if(total>Capacity||blocks>blockCount){Map();return;}
            int k=0;
            Selected=Original=Mid=Close=0;fading=false;fastActive=false;
            Array.Clear(map,0,map.Length);
            for(int i=0;i<cells;i++){
                int active=current[i],old=prior[i];
                if(active<0)continue;
                float stamp=since[i];
                if(old>=0){
                    if(Steady&&fastFade[i]){
                        fastActive=true;
                        stamp=now-(now-stamp)*Duration/Life(i);
                    }
                    WriteBlocks(old,i,-stamp,ref k);
                    Selected+=h.counts[old];fading=true;
                }
                WriteBlocks(active,i,old>=0?stamp:0,ref k);
                Selected+=h.counts[active];
                if(active>=leaf)Original+=h.counts[active];
                else if(Tier(active)>=3)Close+=h.counts[active];
                else if(Tier(active)>=2)Mid+=h.counts[active];
            }
            Mapped=k/4;
            Peak=Math.Max(Peak,Selected);
            if(Selected!=total||Selected>Capacity||Mapped!=blocks)throw new InvalidOperationException("Smooth cut accounting");
            // If a large outgoing page blocks its own replacement, wait for
            // current fades first. With no fades left, the regular cut can
            // use the actual spare budget to resolve the last changes.
            if(waiting&&!fading){
                if(Steady&&allowed<Calm&&!useReserve){
                    // Spending the reserved margin is preferable to replacing
                    // every waiting cell instantly. Retry with no guard.
                    SmoothMap(true);return;
                }
                Map();
            }
            dirty=false;
        }
        void Map(){
            owed=0;
            Array.Clear(map,0,map.Length);
            int k=0,overlap=Adaptive?Capacity:Math.Min(4096,capacity-allowed);
            int spareBlocks=blockCount-cells-(allowed+63)/64;
            float now=Motion?Clock+1:0;
            Selected=Original=0;fading=false;
            if(Steady){fastActive=false;Array.Clear(fastFade,0,cells);}
            if(Adaptive){
                // Spend actual spare capacity, including the space of upgrades still in flight.
                // Keep output ordered by cell so radix ties do not shimmer when priorities change.
                transitions.Clear();
                for(int i=0;i<cells;i++){
                    int id=resolved[i]=Resolve(i);
                    fadeReserved[i]=0;
                    if(id<0)continue;
                    overlap-=h.counts[id];
                    int from=id==current[i]?prior[i]:current[i];
                    if(from<0||from==id||(from!=i&&slots[from]==null))continue;
                    if(id==current[i]&&now-since[i]>=Duration)continue;
                    fadeReserved[i]=h.counts[from];
                    transitions.Add(i);
                }
                // A large outgoing leaf can cover most of a wall. Reserve its fade first.
                transitions.Sort((a,b)=>{
                    int ka=fadeReserved[a]+(resolved[a]==current[a]?500:0);
                    int kb=fadeReserved[b]+(resolved[b]==current[b]?500:0);
                    return ka==kb?a-b:kb.CompareTo(ka);
                });
                foreach(int i in transitions){
                    if(fadeReserved[i]<=overlap)overlap-=fadeReserved[i];
                    else fadeReserved[i]=0;
                }
            }
            for(int i=0;i<cells;i++){
                int id=Adaptive?resolved[i]:Resolve(i),old=current[i];
                if(id<0){prior[i]=current[i]=-1;continue;}
                if(Adaptive)overlap=fadeReserved[i];
                if(old>=0&&prior[i]>=0&&now-since[i]<Duration&&(id!=old||fadeReserved[i]==0))Interrupted++;
                if(id!=old){
                    if(old>=0)Switches++;
                    prior[i]=Motion?old:-1;
                    since[i]=now;
                    current[i]=id;
                }
                int n=h.counts[id],from=prior[i];
                if(from>=0&&(!Motion||now-since[i]>=Duration||h.counts[from]>overlap
                    ||(from!=i&&slots[from]==null)||(h.counts[from]+63)/64>spareBlocks))
                    prior[i]=from=-1;
                if(id>=leaf)Original+=n;
                Selected+=n;
                if(from>=0){
                    if(id!=old)Blends++;
                    WriteBlocks(from,i,-since[i],ref k);
                    spareBlocks-=(h.counts[from]+63)/64;
                    Selected+=h.counts[from];overlap-=h.counts[from];fading=true;
                }
                WriteBlocks(id,i,from>=0?since[i]:0,ref k);
            }
            Mapped=k/4;
            Peak=Math.Max(Peak,Selected);
            if(Selected>Capacity)throw new InvalidOperationException("Visible capacity exceeded");
            dirty=false;
        }
        internal void RefreshTurn(RigsGpu gpu,RigsGpu.Request request){
            if(!Smooth||!observed||Vector3.Dot(lastForward,((Vector3)request.left.depth).normalized)>.94f)return;
            // Pose jumped after the stream worker's update. Build the resident cut
            // now so both eyes see at least the pinned level on this very draw.
            lastForward=((Vector3)request.left.depth).normalized;lastEye=request.left.camera;
            lastLimit=pending.limit;step=0;
            Plan(pending);
            lock(gate){SmoothMap();gpu.PutTable(map);}
        }
        readonly List<uint[]> done=new List<uint[]>();
        public bool Publish(RigsGpu gpu){
            if(observed){
                // Replan immediately after a budget change or snap turn.
                var look=((Vector3)pending.left.depth).normalized;
                Vector3 eye=pending.left.camera;
                float alignment=Vector3.Dot(lastForward,look);
                bool moved=!focused||alignment<.99985f||(lastEye-eye).sqrMagnitude>.0004f;
                if((++step>=(Flow?6:Steady?10:Surface?12:Adaptive?10:6)&&(moved||room>0))||pending.limit!=lastLimit||alignment<.99f){
                    step=0;lastEye=eye;lastForward=look;lastLimit=pending.limit;Plan(pending);
                }
            }
            lock(gate){
                bool consumed=false;
                nextStale=0;stale.Clear();
                // Let go of chunks that have been out of use for a while, so new ones never wait for room.
                if(Flow&&free.Count<Spare&&trimmed!=tick){
                    trimmed=tick;FindStale();
                    for(int n=0;n<MaxPages&&free.Count<Spare&&nextStale<stale.Count;nextStale++)
                        if(tick-lastUse[stale[nextStale]]>Idle){int old=stale[nextStale];Drop(old);barred[old]=tick+Rest;n++;}
                }
                for(int n=0,splats=0;n<MaxPages&&uploads.Count>0;n++){
                    var (id,rows)=uploads.Peek();
                    if(n>0&&splats+h.counts[id]>FrameSplats)break;
                    uploads.Dequeue();busy[id]=false;
                    splats+=h.counts[id];queued-=h.counts[id];
                    consumed=true;done.Add(rows);
                    if(desired[id%cells]==id||Near&&(Flow||warm[id]&&desired[id%cells]<0)&&free.Count>256+(h.counts[id]+63)/64)
                        Upload(id,rows);
                }
                Flush(gpu);
                foreach(var rows in done)ArrayPool<uint>.Shared.Return(rows);
                done.Clear();
                if(fastActive&&Steady&&fading)dirty=true;
                if(!dirty&&fading){
                    for(int i=0;i<cells;i++)if(prior[i]>=0&&Clock+1-since[i]>=Duration){dirty=true;break;}
                }
                if(!dirty)return Near&&(consumed||requests.Count>0);
                if(Smooth)SmoothMap();else Map();
                gpu.PutTable(map);return true;
            }
        }
    }
}
