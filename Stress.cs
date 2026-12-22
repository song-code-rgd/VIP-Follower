using System;
using System.Net;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Diagnostics;
using System.Linq;
namespace LocalCheck {
// Each pair is created on the current computer. The accept socket is closed
// immediately after verifying that it belongs to our matching client.
sealed class Pair:IDisposable {
    TcpClient a,b;
    byte[] message=new byte[256],received=new byte[256],back=new byte[256];
    long serial;
    public Pair(IPAddress target){
        var listener=new TcpListener(target,0);
        try{
            listener.ExclusiveAddressUse=true;listener.Start(1);
            a=new TcpClient(AddressFamily.InterNetwork);
            var dest=(IPEndPoint)listener.LocalEndpoint;
            var ar=a.BeginConnect(target,dest.Port,null,null);
            using(var wait=ar.AsyncWaitHandle){
                if(!wait.WaitOne(1600))throw new TimeoutException("本机 TCP 连接超时");
                a.EndConnect(ar);
            }
            if(!listener.Server.Poll(1500000,SelectMode.SelectRead))throw new TimeoutException("等待 TCP 接收超时");
            b=listener.AcceptTcpClient();
            if(!b.Client.RemoteEndPoint.Equals(a.Client.LocalEndPoint) || !b.Client.LocalEndPoint.Equals(dest))
                throw new IOException("TCP 连接端点不匹配");
            foreach(var c in new[]{a,b}){c.NoDelay=true;c.SendTimeout=1500;c.ReceiveTimeout=1500;}
            for(int i=8;i<message.Length;i++)message[i]=(byte)i;
        }catch{Dispose();throw;}finally{listener.Stop();}
    }
    static void Transfer(NetworkStream from,NetworkStream to,byte[] send,byte[] receive){
        from.Write(send,0,send.Length);
        for(int i=0;i<receive.Length;){
            int size=to.Read(receive,i,receive.Length-i);
            if(size==0)throw new IOException("TCP 已关闭");
            i+=size;
        }
    }
    public void Ping(){
        Buffer.BlockCopy(BitConverter.GetBytes(++serial),0,message,0,8);
        Transfer(a.GetStream(),b.GetStream(),message,received);
        Transfer(b.GetStream(),a.GetStream(),received,back);
        for(int i=0;i<message.Length;i++)if(back[i]!=message[i])throw new IOException("TCP 回包内容不一致");
    }
    public void Dispose(){if(a!=null)a.Close();if(b!=null)b.Close();}
}
sealed class Pressure:IDisposable {
    readonly ManualResetEvent stopped=new ManualResetEvent(false);
    readonly Thread[] workers;
    readonly IPAddress ip;
    readonly Audit audit;
    internal int forceReset;
    public Pressure(IPAddress address,Audit data){
        ip=address; audit=data;
        workers=new Thread[data.Count];
        try{
            for(int i=0;i<workers.Length;i++){
                workers[i]=new Thread(Run){IsBackground=true};workers[i].Start();
            }
        }catch{Dispose();throw;}
    }
    void Run(){
        bool reconnect=false;
        while(!stopped.WaitOne(0) && audit.Elapsed<86400){
            bool connected=false;
            try{
                using(var p=new Pair(ip)){
                    if(stopped.WaitOne(0))break;
                    connected=true; audit.Connected(reconnect);reconnect=true;
                    while(!stopped.WaitOne(0) && audit.Elapsed<86400){
                        if(Interlocked.Exchange(ref forceReset,0)==1)throw new IOException("测试注入断开");
                        var timer=Stopwatch.StartNew();p.Ping();audit.RoundTrip(timer.Elapsed.TotalMilliseconds);
                        if(stopped.WaitOne(audit.Interval))break;
                    }
                }
            }catch(Exception ex){
                if(!stopped.WaitOne(0))audit.Failure(connected,ex.Message);
            }finally{if(connected)audit.Closed();}
            if(stopped.WaitOne(1000))break;
        }
    }
    public void Dispose(){
        stopped.Set();
        foreach(var t in workers)if(t!=null && t.IsAlive)t.Join();
        stopped.Dispose();
    }
}
}
