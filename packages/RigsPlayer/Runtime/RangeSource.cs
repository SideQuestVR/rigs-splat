using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace RigsV6
{
    // Read by the stream's workers. A session-local file keeps compressed ranges for
    // looping playback, never an in-memory copy of the complete clip. Once the first range
    // has arrived, several workers may read different ranges at the same time.
    internal sealed class RangeSource : IDisposable
    {
        // Mono's HttpClient never times out a body that stops arriving (the token doesn't reach the read), and
        // while it looks a host name up it holds a lock that other requests to that host wait on. So the worker
        // keeps its own deadline: a step with no progress for this long ends the request, and the range is retried.
        internal static int StallMs=15000;
        // Ranges to fetch at once. A server answers a small range in 100 to 800 ms, so one at a time is slow.
        internal static int Parallel=8;
        readonly object gate=new object(); // the cache file, its index, the lookup and the counters
        Task<IPAddress[]> lookup;
        readonly Uri uri;
        readonly string fileName;
        readonly Stream cache;
        readonly HttpClient client;
        readonly CancellationToken token;
        readonly int profile;
        readonly Random jitter=new Random(731);
        public long WaitMs;
        readonly Dictionary<long,int> cached=new Dictionary<long,int>();
        readonly Dictionary<long,long> positions=new Dictionary<long,long>();
        EntityTagHeaderValue etag;
        // Segmented movies can exceed 2 GB. Other profiles use the bounded length.
        public long Size{get;private set;}
        public int Length=>(int)Math.Min(Size,int.MaxValue);
        public long Bytes;
        public int Requests,Hits;
        public bool Local=>client==null;
        public RangeSource(byte[] data,CancellationToken cancel)
        {
            token=cancel;
            if(data.Length<12)throw new InvalidDataException("Invalid local RGS6 length");
            cache=new MemoryStream(data,false);Size=data.Length;
        }
        public RangeSource(string url,string folder,CancellationToken cancel,string localPath=null,int simulation=0)
        {
            profile=simulation;
            token=cancel;
            if(localPath!=null){
                // Delete sharing lets the owner of the file delete it while it plays. Windows refuses that
                // otherwise; the open file stays readable until it is closed.
                cache=new FileStream(localPath,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,8192,FileOptions.RandomAccess);
                if(cache.Length<12){
                    cache.Dispose();throw new InvalidDataException("Invalid local RGS6 length");
                }
                Size=cache.Length;
                return;
            }
            uri=new Uri(url,UriKind.Absolute);
            if(uri.Scheme!=Uri.UriSchemeHttps && !(uri.Scheme==Uri.UriSchemeHttp && uri.IsLoopback))
                throw new ArgumentException("Use HTTPS or a loopback HTTP address");
            fileName=Path.Combine(folder,"rigs-"+Guid.NewGuid().ToString("N")+".tmp");
            cache=new FileStream(fileName,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,8192,FileOptions.DeleteOnClose);
            // Outside Windows, delete-on-close is an unlink at Close, so an app that is killed leaves the file
            // behind. Unlinked now, the open file stays usable and nothing is left.
            if(Environment.OSVersion.Platform!=PlatformID.Win32NT)File.Delete(fileName);
            client=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false,UseCookies=false});
            // Mono opens two connections to a host unless told otherwise.
            var point=ServicePointManager.FindServicePoint(uri);
            if(point.ConnectionLimit<Parallel)point.ConnectionLimit=Parallel;
        }
        public byte[] Read(long offset,int size,byte[] buffer=null,bool partial=false)
        {
            token.ThrowIfCancellationRequested();
            if(offset<0||size<=0||(Size!=0&&size>Size-offset))throw new InvalidDataException("Invalid range");
            if(buffer!=null&&(partial?buffer.Length<size:buffer.Length!=size))throw new ArgumentException("Wrong range buffer length");
            byte[] data=buffer??new byte[size];
            lock(gate)if(Local||(cached.TryGetValue(offset,out int stored)&&stored==size)){
                cache.Position=Local?offset:positions[offset];
                for(int at=0;at<size;){
                    int n=cache.Read(data,at,size-at);
                    if(n==0)throw new EndOfStreamException();
                    at+=n;
                }
                if(Local)Bytes+=size;else Hits++;
                return data;
            }
            for(int attempt=0;;attempt++){
                try{Fetch(offset,data,size);break;}
                catch(Exception e) when(attempt<7 && !token.IsCancellationRequested &&
                        (e is HttpRequestException || e is System.Net.Sockets.SocketException || e is IOException ||
                        e is WebException || e is OperationCanceledException || e is TimeoutException)){
                    // Mono reports a connection lost during the body as a WebException.
                    token.WaitHandle.WaitOne(Math.Min(2500,100<<attempt));
                }
            }
            lock(gate){
                long end=cache.Length;
                cache.Position=end;cache.Write(data,0,size);
                cached[offset]=size;positions[offset]=end;
            }
            return data;
        }
        void Fetch(long start,byte[] buf,int count)
        {
            long began=System.Diagnostics.Stopwatch.GetTimestamp();
            long end=checked(start+count-1);
            using var request=CancellationTokenSource.CreateLinkedTokenSource(token);
            // Looked up by itself before each request, so a lookup that hangs ends at the deadline and not inside
            // the request, where Mono looks the host up again every two minutes. One still running is waited on.
            Task<IPAddress[]> found;
            lock(gate){
                if(lookup==null||lookup.IsCompleted)lookup=Dns.GetHostAddressesAsync(uri.DnsSafeHost);
                found=lookup;
            }
            Within(found,request);
            using var req=new HttpRequestMessage(HttpMethod.Get,uri);
            req.Headers.Range=new RangeHeaderValue(start,end);
            if(etag!=null)req.Headers.IfMatch.Add(etag);
            Interlocked.Increment(ref Requests);
            using var res=Within(client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,request.Token),request);
            var range=res.Content.Headers.ContentRange;
            if(res.StatusCode!=HttpStatusCode.PartialContent || range==null || range.Unit!="bytes" ||
                range.From!=start || range.To!=end || !range.Length.HasValue || range.Length<=end ||
                (Size>0&&range.Length!=Size) ||
                res.Content.Headers.ContentLength!=count || (etag!=null&&!etag.Equals(res.Headers.ETag)))
                throw new InvalidDataException("Server must supply exact HTTP 206 ranges for one immutable RGS6 clip");
            if(Size==0)Size=range.Length.Value;
            if(start==0 && res.Headers.ETag!=null && !res.Headers.ETag.IsWeak)etag=res.Headers.ETag;
            using var stream=Within(res.Content.ReadAsStreamAsync(),request,res);
            for(int at=0;at<count;){
                int n=Within(stream.ReadAsync(buf,at,count-at,request.Token),request,res);
                if(n==0)throw new EndOfStreamException("Short HTTP range");
                at+=n;
            }
            // Delay the availability of each complete range on the worker only.
            // Account for actual fetch time. Cache hits and local seeks bypass Fetch.
            if(profile>0){
                int mbps=profile==1?50:profile==2?12:4;
                int rtt=profile==1?20:profile==2?60:120;
                int spread=profile==1?6:profile==2?20:45;
                double elapsed=(System.Diagnostics.Stopwatch.GetTimestamp()-began)*1000.0/System.Diagnostics.Stopwatch.Frequency;
                int shift;lock(gate)shift=jitter.Next(-spread,spread+1);
                int ms=(int)Math.Ceiling(rtt+shift+count*.008/mbps-elapsed);
                if(ms>0){
                    if(token.WaitHandle.WaitOne(ms))token.ThrowIfCancellationRequested();
                    Interlocked.Add(ref WaitMs,ms);
                }
            }
            Interlocked.Add(ref Bytes,count);
        }
        // One step of a request. With no result within StallMs, or when the clip stops, the request is cancelled
        // and the response closed, which ends a read that would otherwise wait for good; the step ends on its own.
        T Within<T>(Task<T> step,CancellationTokenSource request,HttpResponseMessage response=null)
        {
            try{if(step.Wait(StallMs,token))return step.GetAwaiter().GetResult();}
            catch(AggregateException){return step.GetAwaiter().GetResult();}
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            try{request.Cancel();}catch(AggregateException){}
            try{response?.Dispose();}catch(Exception){}
            // A response that still arrives is closed, so it doesn't hold one of the host's connections.
            _=step.ContinueWith(t=>{if(t.Status==TaskStatus.RanToCompletion)(t.Result as IDisposable)?.Dispose();else _=t.Exception;});
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"No data from {uri.Host} for {StallMs/1000} s");
        }
        public void Dispose(){client?.Dispose();cache.Dispose();}
    }
}
