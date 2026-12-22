using System;
using System.IO;
using System.ServiceProcess;
namespace Vip {
class SwitchTests {
    sealed class Scenario {
        public Settings a=new Settings{Card=Guid.NewGuid().ToString(),Local="10.90.0.2",LocalBits=24,Bits=24,Target="10.90.0.20",Trigger="172.22.0.20",Live=true};
        public Settings b,saved;
        public Fake left,right;
        public Switcher manager;
        public int fails;
        public string line;
        public Scenario(bool hot=true,bool gateway=false){
            if(gateway)a.Gateway="10.90.0.1";
            b=Settings.Parse(a.Pack());b.Target="10.90.0.30";
            left=new Fake(a);right=new Fake(b);
            var p=new Plan(a,b,hot);
            manager=new Switcher(hot?new Plan(a):Plan.Parse(p.Pack()),c=>new Engine(c,Side(c),left),c=>Side(c).Read(c),c=>{
                if(fails>0){fails--;throw new IOException("simulated disk failure");}
                saved=c;
            },s=>{});
            if(hot){
                At(0,5000,6000);
                manager.Begin(p);
            }
        }
        Fake Side(Settings c){return c.Target==a.Target?left:right;}
        public void At(params int[] times){foreach(int t in times)line=manager.Tick(t,()=>false);}
    }
    public static void Run(Action<bool,string> check){
        string order="";
        Action start=()=>order+="S",stop=()=>order+="X";
        Operations.Run(ServiceAction.Start,ServiceControllerStatus.Stopped,stop,start);
        Operations.Run(ServiceAction.Stop,ServiceControllerStatus.Running,stop,start);
        Operations.Run(ServiceAction.Restart,ServiceControllerStatus.Running,stop,start);
        check(order=="SXXS","start/stop/restart sequence");
        check(!Operations.Allowed(ServiceAction.Start,ServiceControllerStatus.Running) &&
            !Operations.Allowed(ServiceAction.Stop,ServiceControllerStatus.Stopped) &&
            !Operations.Allowed(ServiceAction.Restart,ServiceControllerStatus.StopPending),"guard service operations in wrong state");
        try{Operations.Run(ServiceAction.Restart,ServiceControllerStatus.Running,()=>{throw new IOException();},start);}catch(IOException){}
        check(order=="SXXS","stop failure prevents unsafe restart");
        var t=new Scenario();t.At(7000,12000,13000,14000);
        check(t.left.current.HasValue && t.right.current.HasValue && t.saved==null,"retain old while verifying new");
        t.At(15000);
        check(t.left.removes==1 && !t.left.current.HasValue && t.right.current.HasValue && t.saved.Target==t.b.Target && !t.manager.Pending,"commit after 3 healthy polls");
        t.manager.Release();check(!t.right.current.HasValue,"manual stop releases committed address");
        t=new Scenario();t.right.used=true;t.At(7000,12000);
        check(t.saved.Target==t.a.Target && t.left.removes==0 && t.right.adds==0 && t.left.current.HasValue,"ARP conflict rolls back without losing old address");
        t=new Scenario();t.right.current=new Row{Stamp=52};t.At(7000);
        check(!t.manager.Pending && t.right.removes==0 && t.right.current.Value.Stamp==52 && t.left.current.HasValue,"never remove a foreign target");
        t=new Scenario();t.At(7000,12000);var r=t.right.current.Value;r.Dad=2;t.right.current=r;t.At(13000);
        check(!t.manager.Pending && t.saved.Target==t.a.Target && t.right.removes==1 && t.left.removes==0,"DAD duplicate rollback");
        t=new Scenario();t.At(7000,12000);r=t.right.current.Value;r.Stamp=300;t.right.current=r;t.At(13000);
        check(!t.manager.Pending && t.right.removes==0 && t.left.current.HasValue,"ownership changed during trial");
        t=new Scenario();t.At(7000,12000);t.right.s.Active=t.left.s.Active=false;t.At(13000,14000);
        check(!t.manager.Pending && !t.left.current.HasValue && !t.right.current.HasValue && t.left.adds==1,"loss of trigger prevents reclaim");
        t=new Scenario();t.At(7000,12000,13000,14000);t.fails=1;t.At(15000);
        check(t.saved.Target==t.a.Target && t.left.removes==0 && t.right.removes==1,"commit IO failure retains original");
        t=new Scenario();t.right.used=true;t.fails=1;t.At(7000,12000);
        check(t.manager.Pending && t.left.current.HasValue && t.saved==null,"failure writing rollback does not delete old");
        t.At(13000);check(!t.manager.Pending && t.saved.Target==t.a.Target,"failed rollback save retried");
        t=new Scenario();t.At(7000,12000);t.right.failIp=100;r=t.right.current.Value;r.Valid=4;t.right.current=r;
        for(int i=13;i<=37;i++)t.At(i*1000);
        check(t.saved.Target==t.a.Target && !t.manager.Pending && t.left.fresh>=2 && t.left.removes==0 && t.right.removes==1,"30s timeout, old lease maintained");
        t=new Scenario(false);t.left.s.Active=t.right.s.Active=false;t.At(0,90000);
        check(t.manager.Pending && t.saved==null && t.left.writes+t.right.writes==0,"standby makes no changes");
        t.left.s.Active=t.right.s.Active=true;t.At(91000,96000,97000,98000,99000);
        check(!t.manager.Pending && t.saved.Target==t.b.Target && t.left.writes==0,"standby verifies new target at promotion");
        t=new Scenario(false);t.right.used=true;t.At(0,5000,10000,11000);
        check(!t.manager.Pending && t.saved.Target==t.a.Target && t.left.adds==1,"restarted service can recover old after failed trial");
        t=new Scenario(false);t.right.used=t.left.used=true;t.At(0,5000,10000,11000);
        check(!t.manager.Pending && t.left.adds==0 && t.right.adds==0 && t.saved.Target==t.a.Target,"both IPs busy, restore config only");
        t=new Scenario();t.At(7000,12000);t.manager.Release();
        check(!t.left.current.HasValue && !t.right.current.HasValue,"stop during pending releases both");
        t=new Scenario(true,true);t.At(7000,12000,13000,14000,15000,16000);
        check(t.left.route.HasValue && t.saved.Target==t.b.Target && t.left.routeLease==45,"route ownership transfers across IP switch");
        t.manager.Release();check(!t.left.route.HasValue,"stop removes transferred route");
        t=new Scenario();t.right.s.Cards[0].Up=false;t.At(7000);
        check(!t.manager.Pending && t.saved.Target==t.a.Target && t.left.current.HasValue,"bad target adapter keeps old");
        string path=Path.Combine(Environment.CurrentDirectory,"switch-"+Guid.NewGuid().ToString("N")+".dat");
        try{
            App.Write(path,t.a.Pack());App.Write(path,new Plan(t.a,t.b,true).Pack());
            var loaded=Plan.Parse(App.Read(path));
            check(loaded.RequireActive && loaded.Display.Target==t.b.Target && loaded.Current.Target==t.a.Target,"durable staged config roundtrip");
            App.Write(path,loaded.Current.Pack());
            check(Plan.Parse(App.Read(path)).Next==null && Settings.Parse(App.Read(path)).Target==t.a.Target,"normal config after rollback");
        }finally{File.Delete(path);File.Delete(path+".new");}
    }
}
}
