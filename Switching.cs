using System;
using System.IO;
using System.ServiceProcess;
namespace Vip {
// One atomic file contains the last committed configuration and (optionally)
// the tentative configuration. Only the service commits or reverts a live swap.
sealed class Plan {
    internal readonly Settings Current,Next;
    internal readonly bool RequireActive;
    public Settings Display {get{return Next??Current;}}
    public Plan(Settings old,Settings next=null,bool active=false){
        Current=old;Next=next;RequireActive=active;old.Check();
        if(next!=null){
            next.Check();
            if(!ChangesAddress(old,next) || old.Target==next.Trigger || old.Target==next.Local ||
                old.Target==next.Gateway || next.Target==old.Trigger || next.Target==old.Local || next.Target==old.Gateway)
                throw new Exception("新旧地址配置冲突。请分别检查跟随地址、本机地址和网关。");
        }
    }
    public static bool ChangesAddress(Settings a,Settings b){return a!=null && a.Live && b.Live && a.Target!=b.Target;}
    public string Pack(){return Next==null?Current.Pack():Current.Pack()+"\n"+Next.Pack()+"\n"+(RequireActive?"active":"standby");}
    public static Plan Parse(string text){
        string[] p=text.Trim().Replace("\r","").Split('\n');
        if(p.Length==1)return new Plan(Settings.Parse(p[0]));
        if(p.Length!=3 || (p[2]!="active" && p[2]!="standby"))throw new Exception("待验证的配置文件不完整。");
        return new Plan(Settings.Parse(p[0]),Settings.Parse(p[1]),p[2]=="active");
    }
    public static Plan Read(){return History.Checked(App.Config);}
}
sealed class Switcher {
    readonly Func<Settings,Engine> create;
    readonly Func<Settings,Snapshot> read;
    readonly Action<Settings> save;
    readonly Action<string> log;
    Engine current,trial,retired;
    long since=-1,firstGood=-1;
    int good;
    bool required;
    string rejecting="",message="";
    internal Engine ActiveEngine {get{return current;}}
    public Settings Config {get{return current.C;}}
    public bool Pending {get{return trial!=null;}}
    public Switcher(Plan p,Func<Settings,Engine> make,Func<Settings,Snapshot> query,Action<Settings> persist,Action<string> record){
        create=make;read=query;save=persist;log=record;current=create(p.Current);Begin(p);
    }
    public void Begin(Plan p){
        if(Pending || p.Next==null)return;
        if(Config.Pack()!=p.Current.Pack())throw new InvalidOperationException("服务配置已发生变化，请重新加载。");
        trial=create(p.Next);required=p.RequireActive;since=firstGood=-1;good=0;rejecting="";message="";
        log("验证换址 "+Config.Target+" → "+trial.C.Target);
    }
    public void Release(){
        try{if(trial!=null)trial.Release();}
        finally{try{current.Release();}finally{if(retired!=null)retired.Release();}}
    }
    string Old(long now,Func<bool> stop){
        try{return current.Tick(now,stop);}
        catch(Exception e){
            try{current.Release();}catch(Exception drop){return "原地址清理失败 · "+drop.Message;}
            return "原地址检查异常 · "+e.Message;
        }
    }
    string Cleanup(){
        if(retired==null)return "";
        try{retired.Release();retired=null;return "";}
        catch(Exception e){return " · 旧资源待清理 "+e.Message;}
    }
    string Revert(long now,Func<bool> stop,string reason){
        if(rejecting==""){rejecting=reason;log("换址失败 "+trial.C.Target+" · "+reason);}
        string warning="";
        try{trial.Release();}
        catch(Exception ex){warning=" · 新地址清理待重试 "+ex.Message;}
        if(warning!="")return "回滚中 · "+Old(now,stop)+warning;
        try{save(current.C);}
        catch(Exception e){return "正在保留原配置 · "+Old(now,stop)+" · 写回失败，将重试 "+e.Message;}
        message="换址失败，已回滚配置至 "+Config.Target+" · ";
        trial=null;log(message+rejecting);
        // The original engine still checks the trigger before keeping or reacquiring the address.
        return message+Old(now,stop);
    }
    public string Tick(long now,Func<bool> stop){
        string cleanup=Cleanup();
        if(!Pending)return message+current.Tick(now,stop)+cleanup;
        if(stop()){Release();return "服务正在停止";}
        if(rejecting!="")return Revert(now,stop,rejecting);
        if(retired!=null)return Revert(now,stop,"上次换址后仍有旧资源未清理");
        try{
            bool held=current.Owned;
            if(held)current.Tick(now,stop);
            Snapshot s=read(trial.C);
            if(!s.Active){
                if(required || held || since>=0 || read(Config).Active)
                    return Revert(now,stop,"验证期间未检测到跟随地址");
                return "备机待验证 · 接管时检查 "+trial.C.Target+"，原配置 "+Config.Target;
            }
            string block=s.Block(trial.C);
            if(block!=null)return Revert(now,stop,block);
            if(since<0)since=now;
            if(now-since>=30000)return Revert(now,stop,"新地址未在 30 秒内稳定");
            string state=trial.Tick(now,stop);
            if(stop()){Release();return "服务正在停止";}
            if(trial.Rejected)return Revert(now,stop,state);
            if(!trial.Ready){good=0;firstGood=-1;return "验证 "+trial.C.Target+" · "+state;}
            if(firstGood<0)firstGood=now;
            ++good;
            if(good<3 || now-firstGood<2000)return "验证 "+trial.C.Target+" · 地址就绪 "+good+"/3";
            if(!trial.Verify())return Revert(now,stop,"新地址最终复核失败");
            if(stop()){Release();return "服务正在停止";}
            // Persist first. An I/O error must not tear down the original address.
            save(trial.C);
        }catch(Exception e){return Revert(now,stop,e.Message);}
        retired=current;current=trial;trial=null;
        current.TakeRoute(retired);
        string suffix=Cleanup();
        message="";log("已确认新地址 "+Config.Target+suffix);
        return "新地址已验证 · "+Config.Target+suffix;
    }
}
enum ServiceAction {Start,Stop,Restart}
static class Operations {
    internal static bool Allowed(ServiceAction action,ServiceControllerStatus state){
        return action==ServiceAction.Start?state==ServiceControllerStatus.Stopped:state==ServiceControllerStatus.Running;
    }
    internal static void Run(ServiceAction action,ServiceControllerStatus state,Action stop,Action start){
        if(!Allowed(action,state))throw new InvalidOperationException("服务状态已经变化，请刷新后重试。");
        if(action!=ServiceAction.Start)stop();
        if(action!=ServiceAction.Stop)start();
    }
}
}
