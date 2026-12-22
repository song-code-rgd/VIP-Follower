using System;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Linq;
using System.Threading;
using System.Collections.Generic;

namespace LocalCheck {
[StructLayout(LayoutKind.Explicit,Size=80)]
struct Info {
    [FieldOffset(0)] internal ushort Family;
    [FieldOffset(4)] internal uint Address;
    [FieldOffset(40)] internal uint Index;
    [FieldOffset(52)] internal uint Seconds;
    [FieldOffset(61)] internal byte Skip;
    [FieldOffset(64)] internal int Dad;
    [FieldOffset(72)] internal long Stamp;
}
class Watch {
    [DllImport("iphlpapi.dll")] static extern uint GetUnicastIpAddressEntry(ref Info row);
    public IPAddress IP;
    public uint Index;
    public Info Read(){
        var r=new Info{Family=2,Address=BitConverter.ToUInt32(IP.GetAddressBytes(),0),Index=Index};
        uint code=GetUnicastIpAddressEntry(ref r);
        if(code!=0 || r.Dad!=4)throw new Exception("该地址在本机缺失或未就绪");
        return r;
    }
    internal static bool IsVip(Info r){return r.Skip==1 && r.Seconds>0 && r.Seconds<=3600 && r.Stamp!=0;}
    public static List<Watch> Find(){
        var result=new List<Watch>();
        foreach(var n in NetworkInterface.GetAllNetworkInterfaces()){
            if(n.OperationalStatus!=OperationalStatus.Up || !n.Supports(NetworkInterfaceComponent.IPv4))continue;
            var p=n.GetIPProperties();
            foreach(var a in p.UnicastAddresses){
                if(a.Address.AddressFamily!=AddressFamily.InterNetwork || IPAddress.IsLoopback(a.Address))continue;
                Watch w=new Watch{IP=a.Address,Index=(uint)p.GetIPv4Properties().Index};
                try{if(IsVip(w.Read()))result.Add(w);}catch{}
            }
        }
        return result;
    }
    public override string ToString(){return IPAddress.IsLoopback(IP)?"127.0.0.1  (回环演练)":IP.ToString();}
}
class Meter {
    public int Good, Bad, Renew, Replaced, Gaps;
    long stamp;
    uint last;
    double previous=-1;
    public void Record(double time,Info? item,bool http){
        if(previous>=0 && time-previous>5)Gaps++;
        previous=time;
        if(item.HasValue){
            var r=item.Value;
            if(stamp!=0){
                if(stamp!=r.Stamp)Replaced++;
                else if(r.Seconds>last)Renew++;
            }
            stamp=r.Stamp; last=r.Seconds;
        }
        if(http && item.HasValue)Good++;else Bad++;
    }
    public string Result(double seconds){
        if(Bad+Gaps+Replaced>0)return "发现中断、重建或采样空档，请检查日志";
        if(seconds<180 || Good<70)return "持续检查中，建议至少运行 3 分钟";
        if(Renew==0)return "HTTP 正常，未观测到剩余有效期回升";
        return "本机抽样正常，已观察到地址续期";
    }
}
class Page:IDisposable {
    readonly TcpListener server;
    readonly string path="/"+Guid.NewGuid().ToString("N")+"/";
    readonly string endpoint;
    volatile bool closed;
    public readonly string Url;
    public Page(IPAddress ip){
        server=new TcpListener(ip,0);server.ExclusiveAddressUse=true;server.Start(8);
        endpoint=server.LocalEndpoint.ToString();
        Url="http://"+endpoint+path;
        new Thread(Run){IsBackground=true}.Start();
    }
    void Run(){
        while(!closed){
            try{
                using(var c=server.AcceptTcpClient()){
                    if(!NetworkInterface.GetAllNetworkInterfaces().Any(n=>n.GetIPProperties().UnicastAddresses.Any(a=>a.Address.Equals(((IPEndPoint)c.Client.RemoteEndPoint).Address))))continue;
                    c.ReceiveTimeout=1200;c.SendTimeout=1200;
                    using(var stream=c.GetStream()){
                        byte[] b=new byte[8192];int len=0;
                        var clock=Stopwatch.StartNew();
                        while(len<b.Length && clock.ElapsedMilliseconds<1500){
                            int got=stream.Read(b,len,b.Length-len);if(got==0)break;
                            len+=got;string header=Encoding.ASCII.GetString(b,0,len);
                            if(!header.Contains("\r\n\r\n"))continue;
                            if(!header.StartsWith("GET "+path+" HTTP/1.",StringComparison.Ordinal) ||
                               header.IndexOf("\r\nHost: "+endpoint+"\r\n",StringComparison.OrdinalIgnoreCase)<0)break;
                            string local=c.Client.LocalEndPoint.ToString();
                            string body="<!doctype html><html lang=zh-CN><meta charset=utf-8><meta name=viewport content='width=device-width, initial-scale=1'><title>VIP 访问验证</title>"+
                              "<style>body{font:17px system-ui,sans-serif;color:#15354a;background:#edf4f7;padding:9vh 6vw}main{margin:auto;max-width:660px;padding:42px;background:white;border-top:6px solid #007467}strong{color:#007467}h1{font:600 clamp(20px,4vw,38px) monospace}p{line-height:1.7;color:#516778}</style>"+
                              "<main><strong>✓ 本机 HTTP 请求已到达</strong><p>服务器实际接收地址</p><h1>"+local+"</h1><p>本次请求时间　"+DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"</p><p>刷新页面可重新请求。请在测试窗口查看连续访问结果和地址续期次数。</p></main></html>";
                            byte[] payload=Encoding.UTF8.GetBytes(body);
                            byte[] head=Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: "+payload.Length+"\r\nCache-Control: no-store\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'\r\nConnection: close\r\n\r\n");
                            stream.Write(head,0,head.Length);stream.Write(payload,0,payload.Length);break;
                        }
                    }
                }
            }catch{if(!closed)Thread.Sleep(20);}
        }
    }
    public bool Check(){
        var req=(HttpWebRequest)WebRequest.Create(Url);req.Proxy=null;req.KeepAlive=false;req.AllowAutoRedirect=false;req.Timeout=1500;req.ReadWriteTimeout=1500;
        using(var res=(HttpWebResponse)req.GetResponse())
        using(var reader=new StreamReader(res.GetResponseStream()))
            return res.StatusCode==HttpStatusCode.OK && reader.ReadToEnd().Contains("<h1>"+endpoint+"</h1>");
    }
    public void Dispose(){closed=true;server.Stop();}
}
}
