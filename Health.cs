using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.Principal;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.Threading;
using System.Linq;

namespace Vip {
sealed class History {
    readonly string path;
    string confirmed;
    internal string Message="";
    internal History(string file){path=file;}
    internal static string[] Files(string path){return new[]{path+".intent",path+".history"};}
    static string Digest(string text){
        using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
    }
    string[] Entries(){
        var file=path+".history";
        return File.Exists(file)?App.Read(file).Split('\n').Where(line=>{
            int i=line.IndexOf(' ');
            return i>0 && Digest(line.Substring(i+1))==line.Substring(0,i);
        }).Take(5).ToArray():new string[0];
    }
    internal int Count {get{return Entries().Length;}}
    internal void Save(Plan p){
        string data=p.Pack();
        // A torn two-file update can downgrade recovery to preview, never authorize an older VIP.
        App.Write(path+".intent",Digest(data)+" "+Digest(p.Current.Pack()));
        App.Write(path,data);
    }
    internal void Confirm(Settings c){
        string data=c.Pack();
        if(confirmed==data)return;
        var entry=Digest(data)+" "+data;
        var old=Entries();
        if(old.FirstOrDefault()!=entry)
            App.Write(path+".history",string.Join("\n",new[]{entry}.Concat(old.Where(x=>x!=entry)).Take(5)));
        confirmed=data;
    }
    internal static Plan Checked(string path){
        var text=App.Read(path);
        var plan=Plan.Parse(text);
        string mark=App.Read(path+".intent");
        if(mark!=Digest(text)+" "+Digest(plan.Current.Pack()))throw new InvalidDataException("配置校验失败。");
        return plan;
    }
    internal Plan Load(){
        try{return Checked(path);}
        catch(IOException){if(File.Exists(path) && File.Exists(path+".intent"))throw;}
        catch(Exception){}
        string intent=File.Exists(path+".intent")?App.Read(path+".intent").Split(' ').Last():"";
        var rows=Entries();
        foreach(var row in rows.OrderByDescending(x=>x.StartsWith(intent+" ",StringComparison.Ordinal))){
            Settings c;
            try{c=Settings.Parse(row.Substring(row.IndexOf(' ')+1));}catch{continue;}
            if(Digest(c.Pack())!=intent)c.Live=false;
            var p=new Plan(c);
            Save(p);
            Message="配置异常，已从备份恢复"+(c.Live?"正式配置":"预览配置")+" · "+c.Target;
            return p;
        }
        throw new InvalidDataException("配置损坏且无可用备份，请核对后重新配置。");
    }
}
// Single writer, bounded snapshot. Readers only accept a stable, even revision
// and a recent monotonic timestamp from the expected service identity.
sealed class Channel:IDisposable {
    internal const string Core=@"Global\VipFollower_Core_13",Proxy=@"Global\VipFollower_Proxy_13";
    const int Capacity=16384;
    readonly MemoryMappedFile map;
    readonly MemoryMappedViewAccessor view;
    long revision;
    internal Channel(string key){
        var acl=new MemoryMappedFileSecurity();
        SecurityIdentifier owner;
        using(var identity=WindowsIdentity.GetCurrent())owner=identity.User;
        acl.SetOwner(owner);
        acl.AddAccessRule(new AccessRule<MemoryMappedFileRights>(owner,MemoryMappedFileRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new AccessRule<MemoryMappedFileRights>(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null),
            MemoryMappedFileRights.Read|MemoryMappedFileRights.ReadPermissions,AccessControlType.Allow));
        map=MemoryMappedFile.CreateNew(key,Capacity,MemoryMappedFileAccess.ReadWrite,MemoryMappedFileOptions.None,acl,HandleInheritability.None);
        try{view=map.CreateViewAccessor();}catch{map.Dispose();throw;}
    }
    internal void Update(string status,string stats,string proof){
        byte[] data=Encoding.UTF8.GetBytes(status.Replace("\0","")+"\0"+stats+"\0"+proof);
        if(data.Length>Capacity-20)throw new InvalidDataException();
        view.Write(0,++revision);Thread.MemoryBarrier();
        view.Write(8,Stopwatch.GetTimestamp());view.Write(16,data.Length);view.WriteArray(20,data,0,data.Length);
        Thread.MemoryBarrier();view.Write(0,++revision);
    }
    internal static string[] Read(string key,SecurityIdentifier owner=null){
        try{
            using(var file=MemoryMappedFile.OpenExisting(key,MemoryMappedFileRights.Read|MemoryMappedFileRights.ReadPermissions)){
                if(!file.GetAccessControl().GetOwner(typeof(SecurityIdentifier)).Equals(owner??new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)))return null;
                using(var v=file.CreateViewAccessor(0,Capacity,MemoryMappedFileAccess.Read)){
                    for(int i=0;i<3;i++){
                        long rev=v.ReadInt64(0);Thread.MemoryBarrier();
                        if(rev==0 || (rev&1)!=0){Thread.Sleep(1);continue;}
                        long age=Stopwatch.GetTimestamp()-v.ReadInt64(8);
                        int size=v.ReadInt32(16);
                        if(size<2 || size>Capacity-20 || age<0 || age>Stopwatch.Frequency*6L)return null;
                        var data=new byte[size];v.ReadArray(20,data,0,size);
                        Thread.MemoryBarrier();
                        if(rev!=v.ReadInt64(0))continue;
                        var parts=Encoding.UTF8.GetString(data).Split('\0');
                        return parts.Length==3?parts:null;
                    }
                }
            }
        }catch(Exception){}
        return null;
    }
    public void Dispose(){view.Dispose();map.Dispose();}
}
sealed class Health:IDisposable {
    readonly Stopwatch uptime=Stopwatch.StartNew();
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly Thread monitor;
    readonly string name;
    long beat,sampled=-10000;
    double cpuTime;
    string resources="";
    Channel channel;
    internal Health(string key){
        name=key;
        monitor=new Thread(Watch){IsBackground=true};monitor.Start();
    }
    internal static bool Expired(long elapsed){return elapsed>=60000;}
    void Watch(){
        while(!stop.WaitOne(2000)){
            if(Expired(uptime.ElapsedMilliseconds-Interlocked.Read(ref beat)) && !stop.WaitOne(0))
                Environment.FailFast("VIP Follower 服务循环已停滞 60 秒，请检查系统日志。");
        }
    }
    internal void Publish(string status,string detail,string proof){
        long now=uptime.ElapsedMilliseconds;Interlocked.Exchange(ref beat,now);
        try{
            if(channel==null)channel=new Channel(name);
            if(now-sampled>=5000){
                using(var proc=Process.GetCurrentProcess()){
                    double total=proc.TotalProcessorTime.TotalMilliseconds;
                    string cpu=sampled<0?"采样中":((total-cpuTime)/Math.Max(1,now-sampled)/Environment.ProcessorCount).ToString("P1");
                    resources="CPU "+cpu+"    内存 "+proc.WorkingSet64/1048576+" MiB    线程 "+proc.Threads.Count+"    句柄 "+proc.HandleCount;
                    sampled=now;cpuTime=total;
                }
            }
            channel.Update(status,"已运行 "+uptime.Elapsed.ToString(@"d\天\ hh\:mm\:ss")+"    "+resources+"\r\n"+detail,proof);
        }catch(Exception){if(channel!=null){channel.Dispose();channel=null;}}
    }
    public void Dispose(){
        stop.Set();monitor.Join();stop.Dispose();
        if(channel!=null)channel.Dispose();
    }
}
}
