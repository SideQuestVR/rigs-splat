using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using NUnit.Framework;
using UnityEngine;

namespace RigsV6.Tests
{
    public sealed class StreamTests
    {
        [OneTimeSetUp] public void Check()=>GpuFixture.RequireCompute();
        static void Wait(RigsStream stream,Func<bool> done){
            var clock=Stopwatch.StartNew();
            while(!done()){
                if(stream.failure!=null)throw stream.failure;
                if(clock.ElapsedMilliseconds>20000)Assert.Fail("Stream timeout at frame "+stream.Current);
                Thread.Sleep(1);
            }
        }
        static RigsStream Open(byte[] file,bool dense=true,int slots=160,int movie=int.MaxValue){
            var stream=new RigsStream(null,null,dense,slots,null,0,file,movie);
            Wait(stream,()=>stream.ready);
            return stream;
        }
        // Serves exact ranges from memory, like a static file host.
        sealed class RangeServer : IDisposable
        {
            HttpListener listener;
            readonly byte[] file;
            readonly int delay;
            readonly Func<int,bool> refuse;
            int count,open,most;
            internal readonly string Url;
            internal int MostAtOnce=>Volatile.Read(ref most);
            internal int Requests=>Volatile.Read(ref count);
            internal RangeServer(byte[] data,int wait=0,Func<int,bool> refuses=null){
                file=data;delay=wait;refuse=refuses;
                var random=new System.Random();
                for(int i=0;;i++){
                    Url=$"http://127.0.0.1:{random.Next(20000,50000)}/";
                    listener=new HttpListener();listener.Prefixes.Add(Url);
                    try{listener.Start();break;}catch(Exception) when(i<20){}
                }
                new Thread(Run){IsBackground=true}.Start();
            }
            void Run(){
                while(true){
                    HttpListenerContext c;
                    try{c=listener.GetContext();}catch(Exception){return;} // closed
                    new Thread(()=>Answer(c)){IsBackground=true}.Start();
                }
            }
            void Answer(HttpListenerContext c){
                int n=Interlocked.Increment(ref count),now=Interlocked.Increment(ref open);
                for(int seen=most;now>seen;seen=most)Interlocked.CompareExchange(ref most,now,seen);
                try{
                    if(delay>0)Thread.Sleep(delay);
                    if(refuse!=null&&refuse(n)){c.Response.StatusCode=404;c.Response.Close();}
                    else{
                        var part=c.Request.Headers["Range"].Substring(6).Split('-');
                        int from=int.Parse(part[0]),to=int.Parse(part[1]);
                        c.Response.StatusCode=206;
                        c.Response.AddHeader("Content-Range",$"bytes {from}-{to}/{file.Length}");
                        c.Response.AddHeader("ETag","\"test\"");
                        c.Response.ContentLength64=to-from+1;
                        c.Response.OutputStream.Write(file,from,to-from+1);
                        c.Response.Close();
                    }
                }catch(Exception){} // the client gave up, or the server closed
                finally{Interlocked.Decrement(ref open);}
            }
            public void Dispose()=>listener.Close();
        }
        [Test] public void SurfacePagesStayWithinTheSlots(){
            using var stream=Open(TestArchives.Surface(),true,2);
            using var gpu=GpuFixture.Create(stream.clip,stream.Slots);
            var rt=GpuFixture.Target(false);
            var cut=new uint[4*stream.clip.Groups];
            for(int page=0;page<4;page++){
                Array.Clear(cut,0,cut.Length);
                for(int g=page*16;g<page*16+16;g++)cut[4*g]=1;
                stream.Plan(cut);
                Wait(stream,()=>{stream.Upload(gpu);return stream.Missing==0;});
                Assert.LessOrEqual(stream.Resident,2);
            }
            Assert.AreEqual(4,stream.Loads);Assert.AreEqual(2,stream.Evictions);
            for(int t=0;t<9;t++){
                int frame=t;
                Wait(stream,()=>stream.Show(frame));
                var r=GpuFixture.View(stream.clip,200000,false,t);
                GpuFixture.Draw(gpu,r,rt);GpuFixture.Inspect(gpu,r);
            }
            GpuFixture.Release(rt);
        }
        [Test] public void FrameMoviesPlayInOrderAndSeek(){
            using var stream=Open(TestArchives.Frames(500,60));
            using var gpu=GpuFixture.Create(stream.clip);
            void Go(int t)=>Wait(stream,()=>{stream.Upload(gpu);return stream.Show(t);});
            for(int t=1;t<130;t++){Go(t%60);Assert.AreEqual(t%60,stream.Current);}
            foreach(int t in new[]{50,12,11,59,0,30})Go(t);
            for(int t=31;t<40;t++)Go(t);
        }
        [Test] public void CurveMoviesDrawAnyPrefix(){
            using var stream=Open(TestArchives.Curves(60000),false,0,50000);
            using var gpu=GpuFixture.Create(stream.clip);
            Assert.AreEqual(50000,gpu.capacity);
            var rt=GpuFixture.Target(true);
            foreach(int t in new[]{0,3,4,10,5,0}){
                Wait(stream,()=>{stream.Upload(gpu);return stream.Show(t);});
                foreach(int n in new[]{50000,26000}){
                    stream.clip.animated.Visible=n;
                    var r=GpuFixture.View(stream.clip,50000,true,t);
                    GpuFixture.Draw(gpu,r,rt);
                    Assert.AreEqual(n,GpuFixture.Inspect(gpu,r));
                    Assert.Greater(GpuFixture.Lit(rt,1),300);
                }
            }
            GpuFixture.Release(rt);
        }
        [Test] public void HttpLoadsOnlyTheRangesItNeeds(){
            var file=TestArchives.SharedSpatial;
            using var server=new RangeServer(file);
            using var stream=new RigsStream(server.Url,Application.temporaryCachePath,true,0);
            Wait(stream,()=>stream.ready);
            Assert.IsFalse(stream.Source.Local);
            Assert.AreEqual(3,stream.Source.Requests); // start, header, coarse level
            Assert.Less(stream.Source.Bytes,file.Length/4);
        }
        // Draws the scan like the player does until done.
        static void Watch(RigsStream stream,RigsGpu gpu,RenderTexture rt,Func<bool> done){
            var pages=stream.clip.spatial;
            int tick=0;
            Wait(stream,()=>{
                pages.ReplayTime=++tick/72f;
                stream.Upload(gpu);
                var r=GpuFixture.View(stream.clip,Math.Max(50000,pages.TierBudget),true,0,0,4);
                pages.Observe(r);
                GpuFixture.Draw(gpu,r,rt);
                return done();
            });
        }
        static string Folder(){
            string path=Path.Combine(Application.temporaryCachePath,"rigs-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);return path;
        }
        // The spool file goes once every worker has ended.
        static void WaitForTheEnd(string folder){
            var clock=Stopwatch.StartNew();
            while(Directory.GetFiles(folder).Length>0){
                Assert.Less(clock.ElapsedMilliseconds,5000,"A worker still runs");Thread.Sleep(5);
            }
            Directory.Delete(folder);
        }
        [Test] public void HttpFetchesSeveralPagesAtOnce(){
            string folder=Folder();
            using(var server=new RangeServer(TestArchives.SharedSpatial,60))
            using(var stream=new RigsStream(server.Url,folder,true,0)){
                Wait(stream,()=>stream.ready);
                Assert.AreEqual(1,server.MostAtOnce);
                var pages=stream.clip.spatial;
                RigsPlayer.DefaultSpatial(pages);
                using var gpu=GpuFixture.Create(stream.clip);
                var rt=GpuFixture.Target(true);
                Watch(stream,gpu,rt,()=>pages.Loads>40&&pages.Missing==0); // 48 pages over a network
                Assert.That(server.MostAtOnce,Is.InRange(RangeSource.Parallel/2+1,RangeSource.Parallel));
                Assert.Greater(GpuFixture.Lit(rt,0),1000);
                GpuFixture.Release(rt);
            }
            WaitForTheEnd(folder);
        }
        [Test] public void ARefusedPageEndsTheStream(){
            string folder=Folder();
            using(var server=new RangeServer(TestArchives.SharedSpatial,20,n=>n==12))
            using(var stream=new RigsStream(server.Url,folder,true,0)){
                Wait(stream,()=>stream.ready);
                RigsPlayer.DefaultSpatial(stream.clip.spatial);
                using var gpu=GpuFixture.Create(stream.clip);
                var rt=GpuFixture.Target(true);
                Assert.Throws<InvalidDataException>(()=>Watch(stream,gpu,rt,()=>false));
                GpuFixture.Release(rt);
                WaitForTheEnd(folder);
            }
        }
        [Test] public void HttpLoopDownloadsOnce(){
            using var server=new RangeServer(TestArchives.Surface());
            using var stream=new RigsStream(server.Url,Application.temporaryCachePath,false,0);
            Wait(stream,()=>stream.ready);
            void Loop(int frames){for(int t=0;t<frames;t++){int frame=t%9;Wait(stream,()=>stream.Show(frame));}}
            Loop(12);
            Thread.Sleep(100); // finish reading ahead
            long bytes=stream.Source.Bytes;
            Loop(27);
            Assert.AreEqual(bytes,stream.Source.Bytes);
        }
    }
}
