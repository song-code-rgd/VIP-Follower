using System;
using System.Net;
using System.Net.Sockets;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace Vip {
sealed class Rule {
    internal readonly int Local;
    internal readonly IPEndPoint Remote;
    internal Rule(int port,IPAddress ip,int target){Local=port;Remote=new IPEndPoint(ip,target);}
}
static class Rules {
    internal static Rule[] Parse(string text){
        var lines=text.Replace("\r","").Split('\n');
        if(text=="" || lines[0]=="off")return new Rule[0];
        if(lines[0]!="on")throw new FormatException("代理开关无效。");
        var result=new List<Rule>();
        foreach(string line in lines.Skip(1)){
            if(string.IsNullOrWhiteSpace(line))continue;
            var p=line.Split(new[]{' ','\t'},StringSplitOptions.RemoveEmptyEntries);
            int local,port;
            if(p.Length!=3 || !int.TryParse(p[0],out local) || local<1024 || local>65535 ||
               !int.TryParse(p[2],out port) || port<1 || port>65535 || result.Any(x=>x.Local==local))
                throw new FormatException("检查端口范围和重复的本机端口。\n"+line);
            Settings.Num(p[1]);
            result.Add(new Rule(local,IPAddress.Parse(p[1]),port));
        }
        if(result.Count<1 || result.Count>16)throw new FormatException("启用时请填写 1 至 16 条转发规则。");
        return result.ToArray();
    }
}
static class Ownership {
    internal static string Check(string proof,IHost host,string destination){
        if(string.IsNullOrEmpty(proof))return null;
        var fields=proof.Split(';');
        var c=Settings.Parse(fields[0]);
        if(!c.Live || destination==c.Target || destination==c.Local || destination==c.Trigger)return null;
        var s=host.Read(c);
        if(!s.Active || s.Block(c)!=null || s.LocalIPs.Contains(destination))return null;
        var r=host.Get(c);
        if(!r.HasValue)return null;
        var row=r.Value;
        return row.Dad==4 && row.Valid>0 && row.Valid<=c.Lease && row.Skip==1 && row.Bits==c.Bits &&
            row.Stamp!=0 && row.Stamp==long.Parse(fields[1]) && row.Luid==ulong.Parse(fields[2])?c.Target:null;
    }
}
// No system proxy, route or adapter changes. Each accepted connection is pinned
// to one explicit source and one configured destination for its entire lifetime.
sealed class Relay:IDisposable {
    readonly Rule[] rules;
    readonly Func<Rule,string> verify;
    readonly int limit;
    readonly object gate=new object();
    readonly List<TcpListener> listeners=new List<TcpListener>();
    readonly HashSet<Session> clients=new HashSet<Session>();
    volatile bool closing;
    long connections,rejected;
    internal string Summary {
        get{lock(gate)return "连接中 "+clients.Count+"    累计建立 "+Interlocked.Read(ref connections)+"    拒绝或异常 "+Interlocked.Read(ref rejected);}
    }
    internal Relay(Rule[] rules,Func<Rule,string> verify,int limit=64){
        this.rules=rules;this.verify=verify;this.limit=limit;
    }
    internal void Start(){
        try{
            foreach(var item in rules){
                var listener=new TcpListener(IPAddress.Loopback,item.Local);
                listener.ExclusiveAddressUse=true;
                listeners.Add(listener);
                listener.Start(64);
            }
            for(int i=0;i<rules.Length;i++)Accept(listeners[i],rules[i]);
        }catch{Dispose();throw;}
    }
    async void Accept(TcpListener listener,Rule rule){
        while(!closing){
            try{
                var socket=await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                Session session=null;
                lock(gate){
                    if(!closing && clients.Count<limit){
                        session=new Session(rule,socket);clients.Add(session);
                    }
                }
                if(session==null){socket.Close();Interlocked.Increment(ref rejected);}
                else Run(session);
                continue;
            }catch(Exception){
                if(closing)return;
                Interlocked.Increment(ref rejected);
            }
            await Task.Delay(1000).ConfigureAwait(false);
        }
    }
    sealed class Session {
        internal readonly Rule Rule;
        internal readonly TcpClient Local,Remote=new TcpClient(AddressFamily.InterNetwork);
        internal volatile string Source;
        internal long Last=Stopwatch.GetTimestamp();
        internal Session(Rule rule,TcpClient client){Rule=rule;Local=client;}
        internal void Close(){Local.Close();Remote.Close();}
        internal async Task Pump(TcpClient from,TcpClient to){
            var buffer=new byte[16384];
            var input=from.GetStream();var output=to.GetStream();
            int count;
            while((count=await input.ReadAsync(buffer,0,buffer.Length).ConfigureAwait(false))>0){
                await output.WriteAsync(buffer,0,count).ConfigureAwait(false);
                Interlocked.Exchange(ref Last,Stopwatch.GetTimestamp());
            }
            to.Client.Shutdown(SocketShutdown.Send);
        }
    }
    async void Run(Session session){
        try{
            var rule=session.Rule;
            var source=verify(rule);
            if(source==null)throw new InvalidOperationException();
            session.Source=source;
            var ip=IPAddress.Parse(source);
            session.Remote.Client.Bind(new IPEndPoint(ip,0));
            using(var timeout=new Timer(_=>session.Close(),null,10000,Timeout.Infinite)){
                await session.Remote.ConnectAsync(rule.Remote.Address,rule.Remote.Port).ConfigureAwait(false);
            }
            if(!((IPEndPoint)session.Remote.Client.LocalEndPoint).Address.Equals(ip) || verify(rule)!=source)
                throw new InvalidOperationException();
            Interlocked.Increment(ref connections);
            var send=session.Pump(session.Local,session.Remote);
            var receive=session.Pump(session.Remote,session.Local);
            var first=await Task.WhenAny(send,receive).ConfigureAwait(false);
            if(first.IsFaulted || first.IsCanceled)session.Close();
            await Task.WhenAll(send,receive).ConfigureAwait(false);
        }catch(Exception){Interlocked.Increment(ref rejected);}
        finally{session.Close();lock(gate)clients.Remove(session);}
    }
    internal void Sweep(){
        Session[] items;
        lock(gate)items=clients.ToArray();
        foreach(var group in items.GroupBy(s=>s.Rule)){
            string source=null;
            try{source=verify(group.Key);}catch{}
            foreach(var s in group){
                if((s.Source!=null && s.Source!=source) ||
                    Stopwatch.GetTimestamp()-Interlocked.Read(ref s.Last)>Stopwatch.Frequency*900L)s.Close();
            }
        }
    }
    public void Dispose(){
        closing=true;
        foreach(var l in listeners)l.Stop();
        Session[] items;
        lock(gate)items=clients.ToArray();
        foreach(var s in items)s.Close();
    }
}
}
