using System;
using System.IO;
using System.ServiceProcess;
using System.Threading;
using System.Diagnostics;
using System.Windows.Forms;
using System.Linq;
using Microsoft.Win32;
namespace Vip {
static class ProxySetup {
    internal const string Name="VipFollowerProxy";
    internal static readonly string FileName=Path.Combine(App.Home,"proxy.dat"), Log=Path.Combine(App.Home,"proxy.log");
    internal static string Read(){return File.Exists(FileName)?App.Read(FileName):"";}
    static bool Installed(){
        using(var k=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+Name)){
            if(k==null)return false;
            if(!string.Equals(k.GetValue("ImagePath") as string,"\""+App.Exe+"\" --proxy",StringComparison.OrdinalIgnoreCase))
                throw new Exception("同名代理服务位于其他位置，拒绝操作。");
            return true;
        }
    }
    static void Disable(){
        Setup.Sc("config "+Name+" start= disabled");
        using(var sc=new ServiceController(Name)){
            if(sc.Status==ServiceControllerStatus.StartPending)sc.WaitForStatus(ServiceControllerStatus.Running,TimeSpan.FromSeconds(15));
            if(sc.Status!=ServiceControllerStatus.Stopped && sc.Status!=ServiceControllerStatus.StopPending)sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped,TimeSpan.FromSeconds(30));
        }
    }
    internal static void Remove(){
        if(!Installed())return;
        Disable();Setup.Sc("delete "+Name);
    }
    internal static void Apply(string data){
        if(!Setup.Installed() || FileVersionInfo.GetVersionInfo(App.Exe).FileVersion!=FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion)
            throw new Exception("请先安装相同版本的跟随服务。");
        var rules=Rules.Parse(data);
        if(rules.Length>0){
            var p=Plan.Read();
            var ips=new WinHost().Read(null).LocalIPs;
            foreach(var rule in rules){
                string ip=rule.Remote.Address.ToString();
                if(ips.Contains(ip) || new[]{p.Current,p.Display}.Any(c=>c.Target==ip || c.Trigger==ip || c.Local==ip))
                    throw new Exception("客户目标不能是本机地址、跟随地址或虚拟 IP。");
            }
        }
        bool exists=Installed();
        if(exists)Disable();
        if(rules.Length==0){
            App.Write(FileName,data);App.Record("出站代理已关闭");return;
        }
        try{
            if(!exists)Setup.Sc("create "+Name+" binPath= \"\\\""+App.Exe+"\\\" --proxy\" start= demand DisplayName= \"VIP Follower - TCP Proxy\"");
            if(!Installed())throw new Exception("未找到代理服务。");
            Setup.Sc("failure "+Name+" reset= 86400 actions= restart/5000/restart/15000/restart/30000");
            App.Write(FileName,data);
            Setup.Sc("config "+Name+" start= delayed-auto");
            using(var sc=new ServiceController(Name)){
                sc.Start();sc.WaitForStatus(ServiceControllerStatus.Running,TimeSpan.FromSeconds(20));
            }
            App.Record("出站代理已开启 · "+rules.Length+" 条");
        }catch(Exception error){
            if(Installed())Disable();
            App.Write(FileName,"off"+data.Substring(2));
            throw new Exception("代理启动失败，已关闭。请检查本机端口占用及代理日志。\n"+error.Message);
        }
    }
}
sealed class ProxyService:ServiceBase {
    readonly ManualResetEvent done=new ManualResetEvent(false);
    Relay relay;
    Thread worker;
    public ProxyService(){ServiceName=ProxySetup.Name;AutoLog=false;CanShutdown=true;}
    static string Verify(Rule rule){
        var info=Channel.Read(Channel.Core);
        if(info==null || info[2]=="" || !Setup.Running())return null;
        return Ownership.Check(info[2],new WinHost(),rule.Remote.Address.ToString());
    }
    protected override void OnStart(string[] args){
        try{
            var rules=Rules.Parse(ProxySetup.Read());
            if(rules.Length==0)throw new InvalidOperationException("代理未启用。");
            done.Reset();
            relay=new Relay(rules,Verify);
            relay.Start();
            worker=new Thread(()=>Loop(rules)){IsBackground=true};worker.Start();
        }catch(Exception e){
            if(relay!=null)relay.Dispose();
            App.AppendLog(ProxySetup.Log,"无法启动 · "+e.Message);throw;
        }
    }
    void Loop(Rule[] rules){
        using(var health=new Health(Channel.Proxy)){
            string previous="";
            while(!done.WaitOne(0)){
                string status;
                try{
                    relay.Sweep();
                    string source=Verify(rules[0]);
                    status=source==null?"等待主服务和有效 VIP":"首条规则已就绪 · 源 IP "+source;
                }catch(Exception e){status="暂停 · "+e.Message;}
                if(status!=previous){App.AppendLog(ProxySetup.Log,status);previous=status;}
                health.Publish(status,relay.Summary,"");
                if(done.WaitOne(1000))break;
            }
        }
    }
    protected override void OnStop(){
        done.Set();relay.Dispose();
        if(worker!=null)worker.Join(5000);
    }
    protected override void OnShutdown(){OnStop();}
}
}
