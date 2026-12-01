#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using Newtonsoft.Json.Linq;

namespace Elts.Operator
{
    /// <summary>
    /// Small loopback-only HTTP bridge for the administrator window. Unity work
    /// stays on the main thread. The socket worker serves immutable snapshots and
    /// admits authenticated commands to a bounded queue; it never calls Unity APIs.
    /// </summary>
    public sealed class AdministratorServer : IDisposable
    {
        public const int PreferredPort=18764, MaximumCommandBytes=16384;
        public sealed class PendingCommand
        {
            public readonly JObject Payload;
            private readonly long enqueuedAt=Stopwatch.GetTimestamp();
            private int status;
            public readonly TaskCompletionSource<string> Completion=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            public PendingCommand(JObject payload){Payload=payload;}
            public bool TryBegin()
            {
                if((Stopwatch.GetTimestamp()-enqueuedAt)/(double)Stopwatch.Frequency>1.2){CancelIfQueued();return false;}
                return Interlocked.CompareExchange(ref status,1,0)==0;
            }
            public void CancelIfQueued()
            {
                if(Interlocked.CompareExchange(ref status,3,0)==0)
                    Completion.TrySetResult("{\"ok\":false,\"message\":\"Action expired before Unity received it. Please try again.\"}");
            }
            public void Complete(string result){Interlocked.Exchange(ref status,2);Completion.TrySetResult(result);}
        }
        private readonly TcpListener listener;
        private readonly Thread worker;
        private readonly string directory;
        private readonly ConcurrentQueue<PendingCommand> commands=new ConcurrentQueue<PendingCommand>();
        private volatile bool stopped;
        private byte[] state=Encoding.UTF8.GetBytes("{\"busy\":true,\"state\":\"Starting\"}");
        private byte[] collection=Encoding.UTF8.GetBytes("{}");
        private byte[] profiles=Encoding.UTF8.GetBytes("{\"revision\":0,\"items\":[]}");
        private byte[] picture=Array.Empty<byte>();
        public string Token {get;}=Guid.NewGuid().ToString("N");
        public string Origin {get;}
        public string Url => Origin+"/#"+Token;
        private readonly ConcurrentDictionary<string,string> exports=new ConcurrentDictionary<string,string>();
        private string lastExport="",lastExportId="";
        public string RegisterExport(string path)
        {
            if(path.Length==0)return "";
            if(path!=lastExport){lastExport=path;lastExportId=Guid.NewGuid().ToString("N");exports[lastExportId]=path;}
            return lastExportId;
        }
        public void ClearDownloads()
        {
            exports.Clear();
            lastExport = lastExportId = "";
        }

        public AdministratorServer(string directory)
        {
            this.directory=directory;
            listener=new TcpListener(IPAddress.Loopback,PreferredPort);
            try{listener.Start(8);}
            catch(SocketException){listener=new TcpListener(IPAddress.Loopback,0);listener.Start(8);}
            Origin="http://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;
            worker=new Thread(Serve){IsBackground=true,Name="ELTS administrator loopback"};worker.Start();
        }
        /// <summary>
        /// Head movement graph data: (run folder name, source, window seconds, from ticks, to ticks) to JSON;
        /// a negative tick bound is open. Called on request threads, straight from the files, so graphs
        /// refresh without waiting for a Unity frame.
        /// </summary>
        public Func<string,string,double,long,long,string>? HeadMotion;
        public void PublishState(string json)=>Volatile.Write(ref state,Encoding.UTF8.GetBytes(json));
        public void PublishCollection(string json)=>Volatile.Write(ref collection,Encoding.UTF8.GetBytes(json));
        public void PublishProfiles(string json)=>Volatile.Write(ref profiles,Encoding.UTF8.GetBytes(json));
        public void PublishImage(byte[] jpeg)=>Volatile.Write(ref picture,jpeg);
        public bool TryTakeCommand(out PendingCommand command)=>commands.TryDequeue(out command);
        // Only render preview frames while an authenticated dashboard has requested them recently.
        // Keep the largest recently visible pane when two dashboards share a player.
        private readonly long[] previewRequests = new long[3];
        public int RequestedPreviewWidth
        {
            get
            {
                long now = Stopwatch.GetTimestamp();
                for (int tier = 2; tier >= 0; tier--)
                {
                    long request = Interlocked.Read(ref previewRequests[tier]);
                    if (request != 0 && now - request < 2 * Stopwatch.Frequency)
                        return tier == 2 ? Int32.MaxValue : (tier == 1 ? 960 : 640);
                }
                return 0;
            }
        }
        private int connections;
        private void Serve()
        {
            while(!stopped)
            {
                try
                {
                    var client=listener.AcceptTcpClient();
                    if(Interlocked.Increment(ref connections)>12){Interlocked.Decrement(ref connections);client.Dispose();continue;}
                    ThreadPool.QueueUserWorkItem(_=> {
                        try { using(client){client.ReceiveTimeout=1500;client.SendTimeout=10000;using(var stream=client.GetStream())Handle(stream);} }
                        catch(Exception){ /* Isolate a disconnected download or malformed request. */ }
                        finally {Interlocked.Decrement(ref connections);}
                    });
                }
                catch(SocketException){if(stopped)return;}
                catch(IOException){ }
                catch(ObjectDisposedException){if(stopped)return;}
                catch(Exception){ /* A malformed request cannot terminate the bridge. */ }
            }
        }
        private void Handle(NetworkStream stream)
        {
            // Bound both headers and body. No chunked requests or file-system
            // routing are accepted; the browser has an explicit static-asset allowlist.
            var header=new MemoryStream();int matched=0;
            while(header.Length<8192 && matched<4)
            {
                int next=stream.ReadByte();if(next<0)return;header.WriteByte((byte)next);
                byte expected=matched%2==0?(byte)'\r':(byte)'\n';
                matched=next==expected?matched+1:(next=='\r'?1:0);
            }
            if(matched<4){Respond(stream,400,"text/plain",Encoding.UTF8.GetBytes("Header too large"));return;}
            string[] lines=Encoding.ASCII.GetString(header.ToArray()).Split(new[]{"\r\n"},StringSplitOptions.None);
            string[] request=lines[0].Split(' ');
            if(request.Length!=3 || !request[1].StartsWith("/",StringComparison.Ordinal)){Respond(stream,400,"text/plain",Array.Empty<byte>());return;}
            string method=request[0],route=request[1].Split('?')[0],token="",origin="",host="";int length=0;
            foreach(string line in lines)
            {
                int colon=line.IndexOf(':');if(colon<0)continue;
                string name=line.Substring(0,colon).Trim().ToLowerInvariant(),value=line.Substring(colon+1).Trim();
                if(name=="x-elts-token")token=value;
                if(name=="origin")origin=value;
                if(name=="host")host=value;
                if(name=="content-length" && (!Int32.TryParse(value,out length)||length<0))length=MaximumCommandBytes+1;
            }
            if(host!=new Uri(Origin).Authority){Respond(stream,403,"text/plain",Array.Empty<byte>());return;}
            if((route=="/api/view.jpg" || route.StartsWith("/api/download/",StringComparison.Ordinal)) && request[1].Contains("token="))
            {
                foreach(string part in request[1].Substring(request[1].IndexOf('?')+1).Split('&'))
                    if(part.StartsWith("token=",StringComparison.Ordinal))token=part.Substring(6);
            }
            if(route.StartsWith("/api/",StringComparison.Ordinal) && token!=Token)
            {Respond(stream,403,"application/json",Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Open the administrator link from this Unity session.\"}"));return;}
            if(method=="GET")
            {
                if(route.StartsWith("/api/download/",StringComparison.Ordinal))
                {
                    if(!exports.TryGetValue(route.Substring("/api/download/".Length),out var path) || !File.Exists(path))
                    {Respond(stream,404,"text/plain",Encoding.UTF8.GetBytes("Export no longer available. Create a new export."));return;}
                    using(var downloadFile=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                    {
                        byte[] headers=Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: "+(path.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)?"application/zip":path.EndsWith(".xlsx",StringComparison.OrdinalIgnoreCase)?"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet":path.EndsWith(".csv",StringComparison.OrdinalIgnoreCase)?"text/csv; charset=utf-8":"application/vnd.sqlite3")+"\r\nContent-Disposition: attachment; filename=\""+Path.GetFileName(path)+"\"\r\nContent-Length: "+downloadFile.Length+"\r\nConnection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n\r\n");
                        stream.Write(headers,0,headers.Length);downloadFile.CopyTo(stream);
                    }
                    return;
                }
                if(route=="/api/state")
                {
                    if (!request[1].Contains("preview=0"))
                    {
                        int tier = request[1].Contains("preview=small") ? 0 : request[1].Contains("preview=medium") ? 1 : 2;
                        Interlocked.Exchange(ref previewRequests[tier], Stopwatch.GetTimestamp());
                    }
                    Respond(stream,200,"application/json",Volatile.Read(ref state));return;
                }
                if(route=="/api/profiles"){Respond(stream,200,"application/json",Volatile.Read(ref profiles));return;}
                if(route=="/api/data"){Respond(stream,200,"application/json",Volatile.Read(ref collection));return;}
                if(route=="/api/motion")
                {
                    string run="",source="position",window="0";long fromTicks=-1,toTicks=-1;
                    int query=request[1].IndexOf('?');
                    if(query>=0)
                        foreach(string part in request[1].Substring(query+1).Split('&'))
                        {
                            int equals=part.IndexOf('=');if(equals<0)continue;
                            string name=part.Substring(0,equals),value=Uri.UnescapeDataString(part.Substring(equals+1));
                            if(name=="run")run=value;else if(name=="source")source=value;else if(name=="window")window=value;
                            else if(name=="from" && !Int64.TryParse(value,out fromTicks))fromTicks=-1;
                            else if(name=="to" && !Int64.TryParse(value,out toTicks))toTicks=-1;
                        }
                    string motion;
                    try
                    {
                        if(HeadMotion==null || !Double.TryParse(window,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out double seconds))
                            throw new ArgumentException("Graph data is unavailable.");
                        motion=HeadMotion(run,source,seconds,fromTicks,toTicks);
                    }
                    catch(Exception error) when(error is IOException || error is ArgumentException || error is InvalidOperationException || error is UnauthorizedAccessException)
                    {motion=Newtonsoft.Json.JsonConvert.SerializeObject(new{ok=false,message=error.Message});}
                    Respond(stream,200,"application/json",Encoding.UTF8.GetBytes(motion));return;
                }
                if(route=="/api/view.jpg")
                {var image=Volatile.Read(ref picture);Respond(stream,image.Length==0?204:200,"image/jpeg",image);return;}
                string? file=route=="/"?"index.html":route=="/styles.css"?"styles.css":route=="/app.js"?"app.js":route=="/workflows.js"?"workflows.js":route=="/data-viewer.js"?"data-viewer.js":null;
                if(file!=null && File.Exists(Path.Combine(directory,file)))
                {Respond(stream,200,file.EndsWith("css")?"text/css":file.EndsWith("js")?"text/javascript":"text/html",File.ReadAllBytes(Path.Combine(directory,file)));return;}
                Respond(stream,404,"text/plain",Encoding.UTF8.GetBytes("Not found"));return;
            }
            if(method!="POST" || route!="/api/command" || origin!=Origin || length>MaximumCommandBytes)
            {Respond(stream,400,"text/plain",Encoding.UTF8.GetBytes("Invalid command"));return;}
            var body=new byte[length];int read=0;
            while(read<length){int count=stream.Read(body,read,length-read);if(count==0)return;read+=count;}
            if(commands.Count>=8){Respond(stream,429,"application/json",Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Please wait for the current action.\"}"));return;}
            PendingCommand command;
            try{command=new PendingCommand(JObject.Parse(Encoding.UTF8.GetString(body)));}
            catch{Respond(stream,400,"application/json",Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Invalid JSON.\"}"));return;}
            commands.Enqueue(command);
            // A queued action is processed at the next Unity Update. Never wait
            // for an entire recording or preparation operation on the socket.
            if(!command.Completion.Task.Wait(1200))command.CancelIfQueued();
            string result=command.Completion.Task.IsCompleted?command.Completion.Task.Result:
                "{\"ok\":true,\"message\":\"Action is being processed.\"}";
            Respond(stream,200,"application/json",Encoding.UTF8.GetBytes(result));
        }
        private static void Respond(NetworkStream stream,int code,string type,byte[] bytes)
        {
            string status=code==200?"OK":code==204?"No Content":code==403?"Forbidden":code==404?"Not Found":"Bad Request";
            byte[] header=Encoding.ASCII.GetBytes("HTTP/1.1 "+code+" "+status+"\r\nContent-Type: "+type+"\r\nContent-Length: "+bytes.Length+
                "\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n\r\n");
            stream.Write(header,0,header.Length);if(bytes.Length>0)stream.Write(bytes,0,bytes.Length);
        }
        public void Dispose()
        {
            stopped=true;listener.Stop();
            while(commands.TryDequeue(out var pending))pending.CancelIfQueued();
            worker.Join(1800);
        }
    }
}
