using System;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
namespace Vip {
[StructLayout(LayoutKind.Explicit,Size=104)]
public struct Route {
    [FieldOffset(0)] public ulong Luid;
    [FieldOffset(8)] public uint Index;
    [FieldOffset(12)] public ushort Family;
    [FieldOffset(40)] public byte Bits;
    [FieldOffset(44)] public ushort NextFamily;
    [FieldOffset(48)] public uint Gateway;
    [FieldOffset(72)] public byte Site;
    [FieldOffset(76)] public uint Valid;
    [FieldOffset(80)] public uint Preferred;
    [FieldOffset(84)] public uint Metric;
    [FieldOffset(88)] public int Protocol;
    [FieldOffset(95)] public byte Immortal;
    [FieldOffset(96)] public uint Age;
}
public interface IRoutes {
    Route? Read(ulong id,string gateway);
    void Add(ulong id,string gateway,uint seconds);
    void Delete(Route r);
    void Refresh(Route r,uint seconds);
}
public class NativeRoutes:IRoutes {
    const string lib="iphlpapi.dll";
    [DllImport(lib)]static extern void InitializeIpForwardEntry(out Route r);
    [DllImport(lib)]static extern uint GetIpForwardEntry2(ref Route r);
    [DllImport(lib)]static extern uint CreateIpForwardEntry2(ref Route r);
    [DllImport(lib)]static extern uint SetIpForwardEntry2(ref Route r);
    [DllImport(lib)]static extern uint DeleteIpForwardEntry2(ref Route r);
    static Route Key(ulong id,string gateway){
        Route r; InitializeIpForwardEntry(out r);
        r.Luid=id; r.Family=2; r.NextFamily=2; r.Bits=0; r.Site=0;
        r.Gateway=BitConverter.ToUInt32(IPAddress.Parse(gateway).GetAddressBytes(),0);
        return r;
    }
    static void Ok(uint code){if(code!=0)throw new Win32Exception((int)code);}
    public Route? Read(ulong id,string gateway){
        Route r=Key(id,gateway);
        uint res=GetIpForwardEntry2(ref r); if(res==1168)return null;
        Ok(res);return r;
    }
    public void Add(ulong id,string gateway,uint seconds){
        Route r=Key(id,gateway);
        r.Valid=r.Preferred=seconds;r.Metric=GatewayLease.Cost;r.Protocol=3;r.Immortal=0;
        Ok(CreateIpForwardEntry2(ref r));
    }
    public void Delete(Route r){uint x=DeleteIpForwardEntry2(ref r);if(x!=1168)Ok(x);}
    public void Refresh(Route r,uint seconds){r.Valid=r.Preferred=seconds;Ok(SetIpForwardEntry2(ref r));}
}
public class GatewayLease {
    public const uint Cost=5000;
    readonly Settings c; readonly IRoutes routes;
    ulong owned; long last;
    uint priorLimit;
    public void Take(GatewayLease old){
        if(old.owned==0 || owned!=0 || c.Card!=old.c.Card || c.Gateway!=old.c.Gateway)return;
        owned=old.owned;old.owned=0;
        priorLimit=Math.Max(old.priorLimit,(uint)old.c.Lease);
        last=-3600000L;
    }
    public GatewayLease(Settings c,IRoutes api){this.c=c;routes=api;}
    bool Match(Route r){return r.Luid==owned && r.Metric==Cost && r.Protocol==3 && r.Valid<=Math.Max(priorLimit,(uint)c.Lease) && r.Immortal==0;}
    public void Drop(){
        if(owned==0)return;
        Route? r=routes.Read(owned,c.Gateway);
        if(r.HasValue && Match(r.Value))routes.Delete(r.Value);
        owned=0;
    }
    public string Ensure(ulong id,long now){
        if(c.Gateway=="")return "";
        if(owned!=0 && owned!=id)Drop();
        Route? r=routes.Read(id,c.Gateway);
        if(!r.HasValue){
            owned=0;
            routes.Add(id,c.Gateway,(uint)c.Lease);priorLimit=0;owned=id;last=now;
            r=routes.Read(id,c.Gateway);
            if(!r.HasValue || !Match(r.Value))throw new Exception("网关属性未通过验证，请核对路由表");
        }
        if(owned==0 || !Match(r.Value)){owned=0;return " · 沿用现有网关 "+c.Gateway;}
        if(now-last>=c.Interval*1000L || r.Value.Valid<=Math.Max(4,c.Interval)){routes.Refresh(r.Value,(uint)c.Lease);priorLimit=0;last=now;}
        return " · 备用网关 "+c.Gateway;
    }
}
}
