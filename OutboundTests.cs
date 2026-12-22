using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
namespace Vip {
static class OutboundTests {
    internal static void Pressure(int seconds){
        if(seconds<1 || seconds>3600)throw new ArgumentOutOfRangeException();
        var receiver=new TcpListener(IPAddress.Loopback,0);receiver.Start();
        var local=new TcpListener(IPAddress.Loopback,0);local.Start();
        int port=Port(local);local.Stop();
        var clients=new TcpClient[12];var servers=new TcpClient[12];
        int samples=0;
        try{
            using(var relay=new Relay(new[]{new Rule(port,IPAddress.Loopback,Port(receiver))},r=>"127.0.0.2")){
                relay.Start();
                for(int i=0;i<clients.Length;i++){
                    clients[i]=new TcpClient("127.0.0.1",port);
                    if(!SpinWait.SpinUntil(()=>receiver.Pending(),5000))throw new Exception("no upstream");
                    servers[i]=receiver.AcceptTcpClient();
                    if(((IPEndPoint)servers[i].Client.RemoteEndPoint).Address.ToString()!="127.0.0.2")throw new Exception("wrong source");
                    clients[i].ReceiveTimeout=servers[i].ReceiveTimeout=3000;
                }
                var watch=System.Diagnostics.Stopwatch.StartNew();
                while(watch.Elapsed.TotalSeconds<seconds){
                    relay.Sweep();
                    for(int i=0;i<clients.Length;i++){
                        var a=clients[i].GetStream();var b=servers[i].GetStream();
                        byte payload=(byte)(samples%251);
                        a.WriteByte(payload);
                        if(b.ReadByte()!=payload)throw new Exception("request mismatch");
                        b.WriteByte(payload);
                        if(a.ReadByte()!=payload)throw new Exception("response mismatch");
                        samples++;
                    }
                    Thread.Sleep(100);
                }
                if(samples<seconds*60)throw new Exception("low sample coverage");
                Console.WriteLine("PASS relay {0:F1}s, 12 persistent connections, {1} responses, {2}",watch.Elapsed.TotalSeconds,samples,relay.Summary);
            }
        }finally{
            foreach(var c in clients.Concat(servers))if(c!=null)c.Close();
            receiver.Stop();
        }
    }
    static bool Closed(TcpClient socket){
        try{socket.ReceiveTimeout=2000;return socket.GetStream().ReadByte()==-1;}
        catch(IOException e){var se=e.InnerException as SocketException;return se!=null && se.SocketErrorCode==SocketError.ConnectionReset;}
    }
    static int Port(TcpListener listener){return ((IPEndPoint)listener.LocalEndpoint).Port;}
    internal static void Run(Action<bool,string> ok,Action<Action,string> fail,Settings c){
        ok(Rules.Parse("").Length==0,"missing proxy settings default off");
        ok(Rules.Parse("off\nbroken").Length==0,"disabled rules cannot forward");
        ok(Rules.Parse("on\n18080 10.1.1.1 80\n18081 10.1.1.2 443").Length==2,"two explicit rules");
        foreach(var entry in new[]{"","80 10.0.1.2 80","18080 10.0.0.1 65536","18080 127.0.0.1 80",
            "18080 0.0.0.0 80","18080 10.0.0.1 80\n18080 10.0.0.2 443","18080 example.com 80"})
            fail(()=>Rules.Parse("on\n"+entry),"invalid proxy rule refused");
        var h=new Fake(c);
        var e=new Engine(c,h,h);
        e.Tick(0,()=>false);e.Tick(5000,()=>false);e.Tick(6000,()=>false);
        string proof=e.Proof;
        ok(Ownership.Check(proof,h,"10.1.1.1")==c.Target && h.writes==1,"read-only source verification");
        ok(Ownership.Check(proof,h,c.Target)==null,"reject forward to VIP itself");
        h.s.Active=false;
        ok(Ownership.Check(proof,h,"10.1.1.1")==null,"trigger lost");
        h.s.Active=true;
        h.failIp=1;e.Tick(15000,()=>false);
        ok(e.Proof==proof,"valid lease during temporary renewal failure");
        e.Tick(16000,()=>false);
        ok(e.Renewals==1 && e.FailedRenewals==1 && e.LastRenewal!=null,"successful retry counted");
        var row=h.current.Value;row.Stamp++;h.current=row;
        ok(Ownership.Check(proof,h,"10.1.1.1")==null,"foreign address rejected");
        e.Tick(17000,()=>false);
        ok(e.Proof=="" && e.Losses==1,"VIP loss revokes proof");
        ok(!Health.Expired(59999) && Health.Expired(60000) && Health.Expired(400000000000L),"watchdog monotonic threshold");
        string key="VipTest"+Guid.NewGuid().ToString("N");
        using(var ipc=new Channel(key)){
            ipc.Update("active","stats","proof");
            var info=Channel.Read(key,System.Security.Principal.WindowsIdentity.GetCurrent().User);
            ok(info!=null && info[0]=="active" && info[2]=="proof","live status and ownership IPC");
            ok(Channel.Read(key,new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid,null))==null,"reject non-service status owner");
            ipc.Update("stopped","","");
            ok(Channel.Read(key,System.Security.Principal.WindowsIdentity.GetCurrent().User)[2]=="","stop clears proof");
        }
        using(var live=new Health(key)){
            live.Publish("live","details","lease");
            var sample=Channel.Read(key,System.Security.Principal.WindowsIdentity.GetCurrent().User);
            ok(sample!=null && sample[1].Contains("CPU") && sample[2]=="lease","watchdog publishes resources");
        }
        var dir=Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory,Guid.NewGuid().ToString("N")));
        try{
            string path=Path.Combine(dir.FullName,"settings.dat");
            var history=new History(path);
            for(int i=1;i<=7;i++){
                c.Interval=i+1;history.Save(new Plan(c));history.Confirm(c);history.Confirm(c);
            }
            ok(history.Count==5,"five distinct confirmed configurations retained");
            App.Write(path,"corrupt");
            ok(history.Load().Current.Live && Plan.Parse(App.Read(path)).Current.Interval==8,"restore latest confirmed settings");
            c.Live=false;history.Save(new Plan(c));App.Write(path,c.Pack().Replace("preview","live"));
            ok(!history.Load().Current.Live,"detect parseable configuration corruption");
            App.Write(path,"bad");
            ok(!history.Load().Current.Live,"never reactivate prior live settings after preview");
        }finally{foreach(var f in dir.GetFiles())f.Delete();dir.Delete();}
        var receiver=new TcpListener(IPAddress.Loopback,0);receiver.Start();
        var local=new TcpListener(IPAddress.Loopback,0);local.Start();
        int port=Port(local);local.Stop();
        string source="127.0.0.2";
        var rule=new Rule(port,IPAddress.Loopback,Port(receiver));
        try{
            using(var relay=new Relay(new[]{rule},r=>Volatile.Read(ref source),1)){
                relay.Start();
                using(var client=new TcpClient("127.0.0.1",port)){
                    ok(SpinWait.SpinUntil(()=>receiver.Pending(),3000),"loopback forwarding");
                    using(var upstream=receiver.AcceptTcpClient()){
                        ok(((IPEndPoint)upstream.Client.RemoteEndPoint).Address.ToString()=="127.0.0.2","customer sees explicitly bound source");
                        upstream.ReceiveTimeout=client.ReceiveTimeout=3000;
                        client.GetStream().WriteByte(87);ok(upstream.GetStream().ReadByte()==87,"send");
                        upstream.GetStream().WriteByte(77);ok(client.GetStream().ReadByte()==77,"response");
                        using(var second=new TcpClient("127.0.0.1",port))ok(Closed(second) && !receiver.Pending(),"connection cap");
                        using(var direct=new TcpClient("127.0.0.1",Port(receiver)))
                        using(var peer=receiver.AcceptTcpClient())
                            ok(((IPEndPoint)peer.Client.RemoteEndPoint).Address.Equals(IPAddress.Loopback),"unproxied request retains normal source");
                        Volatile.Write(ref source,null);
                        relay.Sweep();
                        ok(Closed(client)&&Closed(upstream),"revoke existing session");
                    }
                }
                using(var standby=new TcpClient("127.0.0.1",port))ok(Closed(standby)&&!receiver.Pending(),"no fallback on standby");
            }
            local.Start();local.Stop();ok(true,"stop releases port");
            using(var relay=new Relay(new[]{rule,new Rule(Port(receiver),IPAddress.Loopback,port)},r=>"127.0.0.2")){
                fail(()=>relay.Start(),"occupied listener fails whole rule set");
                local.Start();local.Stop();ok(true,"partial listeners cleaned up");
            }
        }finally{receiver.Stop();local.Stop();}
    }
}
}
