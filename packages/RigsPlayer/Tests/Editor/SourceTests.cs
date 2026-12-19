using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using NUnit.Framework;
using UnityEngine;

namespace RigsV6.Tests
{
    public sealed class SourceTests
    {
        // Serves exact ranges from memory. A request for which stall returns true gets its headers and half its
        // body, then nothing more until the server is disposed: a host whose connection stops mid-answer.
        sealed class StallServer : IDisposable
        {
            readonly HttpListener listener;
            readonly byte[] file;
            readonly Func<int,bool> stall;
            readonly ManualResetEvent release=new ManualResetEvent(false);
            int count;
            internal readonly string Url;
            internal int Requests=>Volatile.Read(ref count);
            internal StallServer(byte[] data,Func<int,bool> stalls){
                file=data;stall=stalls;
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
                    bool hold=stall(Interlocked.Increment(ref count));
                    new Thread(()=>Answer(c,hold)){IsBackground=true}.Start();
                }
            }
            void Answer(HttpListenerContext c,bool hold){
                try{
                    var part=c.Request.Headers["Range"].Substring(6).Split('-');
                    int from=int.Parse(part[0]),to=int.Parse(part[1]),length=to-from+1;
                    c.Response.StatusCode=206;
                    c.Response.AddHeader("Content-Range",$"bytes {from}-{to}/{file.Length}");
                    c.Response.ContentLength64=length;
                    var body=c.Response.OutputStream;
                    if(hold){body.Write(file,from,length/2);body.Flush();release.WaitOne();}
                    else body.Write(file,from,length);
                    c.Response.Close();
                }catch(Exception){} // the client gave up, or the server closed
            }
            public void Dispose(){release.Set();listener.Close();}
        }
        static byte[] Data(int size){var data=new byte[size];new System.Random(5).NextBytes(data);return data;}

        [Test] public void AStalledRangeIsTriedAgain(){
            var file=Data(1<<16);
            using var server=new StallServer(file,n=>n==2);
            using var source=new RangeSource(server.Url,Application.temporaryCachePath,default);
            source.Read(1,16); // the first request after a domain reload is slow to start, so it gets the full deadline
            int saved=RangeSource.StallMs;
            RangeSource.StallMs=1000;
            try{
                byte[] read=null;Exception failed=null;
                var reader=new Thread(()=>{try{read=source.Read(0,file.Length);}catch(Exception e){failed=e;}}){IsBackground=true};
                reader.Start();
                Assert.IsTrue(reader.Join(6000),"The stalled range was not tried again");
                if(failed!=null)throw failed;
                CollectionAssert.AreEqual(file,read);
                Assert.AreEqual(3,source.Requests);Assert.AreEqual(3,server.Requests);
            }finally{RangeSource.StallMs=saved;}
        }
        [Test] public void RangesReadAtTheSameTimeStayApart(){
            var file=Data(1<<20);
            using var server=new StallServer(file,n=>false);
            using var source=new RangeSource(server.Url,Application.temporaryCachePath,default);
            source.Read(0,16);
            const int size=4096;
            Exception failed=null;
            for(int round=0;round<2;round++){ // from the server, then from the spool file
                int next=0;
                var readers=new Thread[RangeSource.Parallel];
                for(int i=0;i<readers.Length;i++){
                    readers[i]=new Thread(()=>{
                        try{
                            for(int n;(n=Interlocked.Increment(ref next))<file.Length/size;){
                                var read=source.Read(n*size,size);
                                for(int k=0;k<size;k++)if(read[k]!=file[n*size+k])throw new Exception("Wrong bytes in range "+n);
                            }
                        }catch(Exception e){failed=e;}
                    }){IsBackground=true};
                    readers[i].Start();
                }
                foreach(var t in readers)Assert.IsTrue(t.Join(20000));
                if(failed!=null)throw failed;
            }
            Assert.AreEqual(256,source.Requests);Assert.AreEqual(255,source.Hits);
            Assert.AreEqual(16+255*size,source.Bytes);
        }
        [Test] public void StoppingEndsAStalledRead(){
            var file=Data(1<<16);
            using var server=new StallServer(file,n=>true);
            using var stop=new CancellationTokenSource();
            using var source=new RangeSource(server.Url,Application.temporaryCachePath,stop.Token);
            Exception ended=null;
            var reader=new Thread(()=>{try{source.Read(0,file.Length);}catch(Exception e){ended=e;}}){IsBackground=true};
            reader.Start();
            var clock=Stopwatch.StartNew();
            while(server.Requests==0&&clock.ElapsedMilliseconds<5000)Thread.Sleep(1);
            Assert.AreEqual(1,server.Requests);
            Thread.Sleep(200);
            stop.Cancel();
            Assert.IsTrue(reader.Join(2000),"The read still waits after the clip stopped");
            Assert.IsInstanceOf<OperationCanceledException>(ended);
        }
        [Test] public void ALocalFileCanBeDeletedWhileItPlays(){
            var file=Data(4096);
            string path=Path.Combine(Application.temporaryCachePath,"rigs-delete-"+Guid.NewGuid().ToString("N")+".rigs");
            File.WriteAllBytes(path,file);
            try{
                using var source=new RangeSource("",Application.temporaryCachePath,default,path);
                File.Delete(path);
                Assert.IsFalse(File.Exists(path));
                CollectionAssert.AreEqual(file,source.Read(0,file.Length));
            }finally{if(File.Exists(path))File.Delete(path);}
        }
    }
}
