using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;

namespace Vip {
public class Settings {
    public string Card, Local, Trigger, Target;
    public int Bits, LocalBits;
    public string Gateway="";
    public static string Mask(int n){
        if(n<1||n>30)throw new Exception("子网前缀需在 1 到 30 之间");
        return new IPAddress(BitConverter.GetBytes(IPAddress.HostToNetworkOrder((int)(uint.MaxValue<<(32-n))))).ToString();
    }
    public static int MaskBits(string m){
        for(int n=1;n<=30;n++)if(Mask(n)==m || "/"+n==m || n.ToString()==m)return n;
        throw new Exception("子网掩码无效，请输入连续掩码或 /1 至 /30。");
    }
    public bool Live;
    public int Lease=45, Interval=10;
    public static uint Num(string text) {
        IPAddress a;
        if (!IPAddress.TryParse(text,out a) || a.AddressFamily!=AddressFamily.InterNetwork || a.ToString()!=text)
            throw new Exception("请输入完整的 IPv4 地址。");
        byte[] b=a.GetAddressBytes();
        if(b[0]==0 || b[0]>=224 || b[0]==127 || (b[0]==169 && b[1]==254)) throw new Exception("请使用有效的业务网 IPv4 地址。");
        return ((uint)b[0]<<24)|((uint)b[1]<<16)|((uint)b[2]<<8)|b[3];
    }
    public void Check() {
        Guid.Parse(Card);
        if(Lease<30 || Lease>3600 || Interval<2 || Interval>600 || Interval*3>Lease)
            throw new Exception("有效期为 30 至 3600 秒，续期间隔为 2 至 600 秒，且不得超过有效期的三分之一。");
        uint a=Num(Local), b=Num(Target), t=Num(Trigger);
        if(Bits<1 || Bits>30) throw new Exception("仅支持 /1 至 /30 的 IPv4 子网。");
        if(LocalBits<1 || LocalBits>30 || Bits<LocalBits)throw new Exception("虚拟地址网段不能大于本机网段，以免覆盖其他路由。");
        uint mask=uint.MaxValue << (32-Bits);
        if(a==b||a==t||b==t) throw new Exception("三个地址必须互不相同。");
        if((a&mask)!=(b&mask)) throw new Exception("客户虚拟 IP 必须与所选本机 IP 位于同一子网。");
        if(Gateway!=""){
            uint g=Num(Gateway);
            if(g==a||g==b||g==t||(g&mask)!=(b&mask)||(g&~mask)==0||(g&~mask)==~mask)throw new Exception("网关必须是同一子网内独立的可用主机地址。");
        }
        if((a&~mask)==0||(a&~mask)==~mask)throw new Exception("所填掩码会使本机地址成为网络或广播地址。");
        if((b&~mask)==0 || (b&~mask)==~mask) throw new Exception("不能使用网络地址或广播地址。");
    }
    public string Pack() {
        Check();
        return string.Join("|",new[]{Card,Local,Trigger,Target,Bits.ToString(),Live?"live":"preview",LocalBits.ToString(),Gateway,Lease.ToString(),Interval.ToString()});
    }
    public static Settings Parse(string s) {
        string[] p=s.Trim().Split('|');
        if((p.Length!=8 && p.Length!=10) || (p[5]!="live" && p[5]!="preview")) throw new Exception("配置格式错误");
        Settings c=new Settings {Card=p[0],Local=p[1],Trigger=p[2],Target=p[3],Bits=int.Parse(p[4]),Live=p[5]=="live",LocalBits=int.Parse(p[6]),Gateway=p[7]};
        if(p.Length==10){c.Lease=int.Parse(p[8]);c.Interval=int.Parse(p[9]);}
        c.Check(); return c;
    }
}
[StructLayout(LayoutKind.Explicit,Size=80)]
public struct Row {
    [FieldOffset(0)] public ushort Family;
    [FieldOffset(4)] public uint IP;
    [FieldOffset(32)] public ulong Luid;
    [FieldOffset(40)] public uint Index;
    [FieldOffset(44)] public int Prefix;
    [FieldOffset(48)] public int Suffix;
    [FieldOffset(52)] public uint Valid;
    [FieldOffset(56)] public uint Preferred;
    [FieldOffset(60)] public byte Bits;
    [FieldOffset(61)] public byte Skip;
    [FieldOffset(64)] public int Dad;
    [FieldOffset(72)] public long Stamp;
}
public class CardInfo {
    public string Id, Name, IP;
    public int Bits;
    public bool Up, Dhcp;
    public override string ToString(){return IP+"/"+Bits+"    "+Name+(Dhcp?"  [DHCP]":"")+(Up?"":"  [断开]");}
}
public class Snapshot {
    public List<CardInfo> Cards=new List<CardInfo>();
    public HashSet<string> LocalIPs=new HashSet<string>(), Gateways=new HashSet<string>();
    public bool Active, OtherTarget;
    public CardInfo Selected(Settings c){return Cards.FirstOrDefault(x=>x.Id==c.Card && x.IP==c.Local && x.Bits==c.LocalBits);}
    public string Block(Settings c) {
        CardInfo n=Selected(c);
        if(n==null) return "找不到原网卡、本机 IP 或前缀已变更";
        if(n.Dhcp) return "客户网卡使用 DHCP，请先由管理员规划静态 IP";
        if(!n.Up) return "客户网卡未连接或地址未就绪";
        if(Gateways.Contains(c.Target)||Gateways.Contains(c.Trigger)) return "地址与网关冲突";
        if(LocalIPs.Contains(c.Gateway))return "网关与本机地址冲突";
        if(OtherTarget) return "其他本机网卡已占用客户虚拟 IP";
        return null;
    }
}
public interface IHost {
    Snapshot Read(Settings c);
    Row? Get(Settings c);
    bool Occupied(Settings c);
    Row Add(Settings c);
    void Renew(Row r,uint seconds);
    void Remove(Row r);
}
public class WinHost:IHost {
    const string lib="iphlpapi.dll";
    [DllImport(lib)] static extern void InitializeUnicastIpAddressEntry(out Row r);
    [DllImport(lib)] static extern uint GetUnicastIpAddressEntry(ref Row r);
    [DllImport(lib)] static extern uint CreateUnicastIpAddressEntry(ref Row r);
    [DllImport(lib)] static extern uint SetUnicastIpAddressEntry(ref Row r);
    [DllImport(lib)] static extern uint DeleteUnicastIpAddressEntry(ref Row r);
    [DllImport(lib)] static extern uint ConvertInterfaceGuidToLuid(ref Guid g,out ulong luid);
    [DllImport(lib)] static extern uint SendARP(uint dest,uint src,byte[] mac,ref uint len);
    static void Ok(uint x){if(x!=0)throw new Win32Exception((int)x);}
    static uint Addr(string s){return BitConverter.ToUInt32(IPAddress.Parse(s).GetAddressBytes(),0);}
    static Row Key(string id,string ip){
        Row r; InitializeUnicastIpAddressEntry(out r);
        Guid g=Guid.Parse(id); Ok(ConvertInterfaceGuidToLuid(ref g,out r.Luid));
        r.Family=2; r.IP=Addr(ip); return r;
    }
    public static Row? Lookup(string id,string ip) {
        Row r=Key(id,ip); uint x=GetUnicastIpAddressEntry(ref r);
        if(x==1168)return null;
        Ok(x); return r;
    }
    public Row? Get(Settings c){return Lookup(c.Card,c.Target);}
    public Snapshot Read(Settings c){
        Snapshot s=new Snapshot(); int count=0;
        foreach(NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces()){
            if(n.NetworkInterfaceType==NetworkInterfaceType.Loopback || !n.Supports(NetworkInterfaceComponent.IPv4))continue;
            var p=n.GetIPProperties();
            foreach(var gateway in p.GatewayAddresses)s.Gateways.Add(gateway.Address.ToString());
            foreach(var u in p.UnicastAddresses){
                if(u.Address.AddressFamily!=AddressFamily.InterNetwork) continue;
                string ip=u.Address.ToString(); s.LocalIPs.Add(ip);
                bool up=n.OperationalStatus==OperationalStatus.Up && u.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred;
                if(c!=null && ip==c.Trigger){
                    count++;
                    s.Active=up;
                }
                if(c!=null && ip==c.Target && n.Id!=c.Card)s.OtherTarget=true;
                if(ip.StartsWith("169.254."))continue;
                int bits=0;
                foreach(byte b in u.IPv4Mask.GetAddressBytes()) for(int i=0;i<8;i++)bits+=(b>>i)&1;
                s.Cards.Add(new CardInfo{Id=n.Id,Name=n.Name,IP=ip,Bits=bits,Up=up,Dhcp=p.GetIPv4Properties().IsDhcpEnabled});
            }
        }
        if(count!=1)s.Active=false;
        return s;
    }
    public bool Occupied(Settings c){
        byte[] mac=new byte[8]; uint len=8;
        uint x=SendARP(Addr(c.Target),Addr(c.Local),mac,ref len);
        if(x==67)return false; // ERROR_BAD_NET_NAME on modern Windows: no ARP response
        Ok(x); return true;
    }

    public Row Add(Settings c){
        Row r=Key(c.Card,c.Target);
        r.Prefix=1; r.Suffix=1; r.Skip=1; r.Bits=(byte)c.Bits;
        r.Valid=r.Preferred=(uint)c.Lease;
        Ok(CreateUnicastIpAddressEntry(ref r));
        Row? got=Get(c);
        if(!got.HasValue)throw new Exception("添加后未能验证地址，暂停接管");
        return got.Value;
    }
    public void Renew(Row r,uint seconds){r.Valid=r.Preferred=seconds; Ok(SetUnicastIpAddressEntry(ref r));}
    public void Remove(Row r){uint x=DeleteUnicastIpAddressEntry(ref r); if(x!=1168)Ok(x);}
}
public class Engine {
    readonly IHost host;
    readonly GatewayLease route;
    public readonly Settings C;
    long stamp; ulong luid;
    long nextTry;
    long failures;
    string lastError="";
    public long Renewals,Losses;
    public DateTime? LastRenewal;
    internal string Proof {get{return Owned && C.Live && !Rejected?C.Pack()+";"+stamp+";"+luid:"";}}
    public long FailedRenewals {get;private set;}
    public long Recovered {get;private set;}
    bool retryGateway;
    long since=-1, retry, renewed, created;
    public bool Ready {get;private set;}
    public bool Rejected {get;private set;}
    string Reject(string msg){Rejected=true;return msg;}
    public bool Verify(){
        Snapshot s=host.Read(C);
        if(!s.Active||s.Block(C)!=null)return false;
        var r=host.Get(C);
        return r.HasValue && Same(r.Value) && r.Value.Dad==4 && r.Value.Valid>0;
    }
    internal void TakeRoute(Engine old){route.Take(old.route);}
    public bool Owned {get{return stamp!=0;}}
    public Engine(Settings c,IHost h,IRoutes routes=null){route=new GatewayLease(c,routes??new NativeRoutes());C=c; C.Check(); host=h;}
    bool Same(Row r){
        return Owned && r.Luid==luid && r.Stamp==stamp && r.Bits==C.Bits && r.Skip==1 && r.Valid<=C.Lease;
    }
    public void Release(){
        since=-1;failures=0;nextTry=0;
        try{route.Drop();}catch{DropAddress();throw;}
        DropAddress();
    }
    void DropAddress(){
        if(!Owned)return;
        Row? r=host.Get(C);
        if(r.HasValue && Same(r.Value))host.Remove(r.Value);
        stamp=0;
    }
    public string Tick(long now,Func<bool> stop){
        Ready=Rejected=false;
        Snapshot s=host.Read(C);
        string block=s.Block(C);
        if(stop() || block!=null || !s.Active){
            Release();
            return Reject(block ?? "待机 · 未在在线网卡检测到可用的跟随地址");
        }
        if(!C.Live)return s.LocalIPs.Contains(C.Target)?"模拟 · 客户地址在本机已存在，请核实占用":"模拟 · 符合接管条件，未改动网卡";
        Row? current;
        try{current=host.Get(C);}
        catch(Win32Exception ex){
            // The trigger and adapter were confirmed above. A transient lookup
            // cannot prove VIP ownership. Never write, delete or renew on this tick.
            if(!Owned || (ex.NativeErrorCode!=1237 && ex.NativeErrorCode!=170 && ex.NativeErrorCode!=1460))throw;
            return "地址读取暂时失败 · 下次检查重新核对归属（"+ex.NativeErrorCode+"）";
        }
        if(Owned){
            if(!current.HasValue || !Same(current.Value)){
                Losses++;route.Drop(); stamp=0; since=-1; retry=now+15000;
                return Reject("地址已变化 · 暂停操作，请核对外部变更");
            }
            Row r=current.Value;
            if(r.Dad==1 && now-created<10000)return "正在等待系统完成地址冲突检测";
            if(r.Dad!=4){
                Release(); retry=now+30000;
                return Reject("地址冲突或状态异常 · 已释放，稍后重试");
            }
            string routeText;
            if(!retryGateway && now<nextTry && r.Valid>3)return lastError;
            bool ipStep=true;
            try{
                if(now-renewed>=C.Interval*1000L || r.Valid<=Math.Max(4,C.Interval)){
                    host.Renew(r,(uint)C.Lease);
                    renewed=now;Renewals++;LastRenewal=DateTime.Now;
                }
                ipStep=false;
                if(retryGateway && now<nextTry)return lastError;
                routeText=route.Ensure(r.Luid,now);
            }catch(Exception e){
                // Keep the verified address until Windows expiry. The next tick repeats
                // ownership, link, DAD and active-node checks before any new write.
                retryGateway=!ipStep; failures++; FailedRenewals++;
                int wait=(int)Math.Min(Math.Min(5,1<<(int)Math.Min(3,failures-1)),Math.Max(1,(int)r.Valid/3));
                nextTry=now+wait*1000L;
                lastError=(ipStep?"IP 续期":"网关维护")+"失败 "+failures+" 次，"+wait+" 秒后重试 · "+e.Message;
                return lastError;
            }
            Ready=r.Valid>0;
            if(failures>0){failures=0;nextTry=0;Recovered++;return "续期维护已恢复 · "+C.Target;}
            return "已挂载 · "+C.Target+" / "+C.Bits+routeText;
        }
        if(current.HasValue||s.LocalIPs.Contains(C.Target)){since=-1;return Reject("本机已有同名 IP · 不接管、不删除，等待释放");}
        if(now<retry)return "保护等待 · 稍后重新检查";
        if(since<0)since=now;
        if(now-since<5000)return "检测到跟随地址 · 等待稳定 5 秒";
        retry=now+15000;
        if(host.Occupied(C))return Reject("ARP 检测到其他设备持有目标 IP · 暂停接管");
        s=host.Read(C);
        if(stop() || !s.Active || s.Block(C)!=null || s.LocalIPs.Contains(C.Target)){since=-1;return Reject("环境已改变 · 取消接管");}
        Row added=host.Add(C);
        if(added.Stamp==0 || added.Skip!=1 || added.Bits!=C.Bits || added.Valid>C.Lease)
            throw new Exception("系统返回的地址属性不符合预期，请检查目标 IP");
        // The probe cooldown belongs to failed attempts, not to this successful lease.
        retry=0;failures=0;nextTry=0;stamp=added.Stamp; luid=added.Luid; created=renewed=now;
        if(stop()){Release(); return "服务正在停止";}
        return "已申请挂载 · 等待系统验证";
    }
}
}
