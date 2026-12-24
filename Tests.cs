using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Drawing;
namespace Vip {
class Fake:IHost,IRoutes {
    public bool used; public int failIp,failRoute,readError; public uint newLease,routeLease;
    public int writes,probes,adds,removes,fresh,routes;
    public Snapshot s=new Snapshot();
    public Row? current;
    public Route? route;
    public Fake(Settings c){s.Active=true;s.Cards.Add(new CardInfo{Id=c.Card,IP=c.Local,Bits=c.LocalBits,Up=true});}
    public Snapshot Read(Settings c){return s;}
    public Row? Get(Settings c){
        if(readError!=0){int code=readError;readError=0;throw new System.ComponentModel.Win32Exception(code);}
        return current;
    }
    public bool Occupied(Settings c){probes++;return used;}
    public Row Add(Settings c){
        writes++;adds++;
        current=new Row{Luid=1,Stamp=100,Bits=(byte)c.Bits,Valid=(uint)c.Lease,Skip=1,Dad=4};return current.Value;
    }
    public void Renew(Row r,uint seconds){fresh++;writes++;if(failIp-->0)throw new Exception("IP temporarily busy");newLease=seconds;r.Valid=seconds;current=r;}
    public void Remove(Row r){removes++;writes++;current=null;}
    public Route? Read(ulong id,string gateway){return route;}
    public void Add(ulong id,string gateway,uint seconds){routes++;routeLease=seconds;route=new Route{Luid=id,Metric=5000,Protocol=3,Valid=seconds};}
    public void Delete(Route r){routes++;route=null;}
    public void Refresh(Route r,uint seconds){routes++;if(failRoute-->0)throw new Exception("route temporarily busy");routeLease=seconds;}
}
class Tests {
    static int passed;
    static void Ok(bool val,string name){if(!val)throw new Exception("FAIL: "+name);Console.WriteLine("PASS "+name);passed++;}
    static void Fail(Action op,string name){bool threw=false;try{op();}catch{threw=true;}Ok(threw,name);}
    static Settings C(){return new Settings{Card=Guid.NewGuid().ToString(),Local="10.80.6.23",Trigger="172.20.8.200",Target="10.80.6.64",LocalBits=23,Bits=24,Live=true};}
    static string Tick(Engine engine,long t){return engine.Tick(t,()=>false);}
    [DllImport("shell32.dll", CharSet=CharSet.Unicode)]static extern IntPtr CommandLineToArgvW(string args,out int count);
    [DllImport("kernel32.dll")]static extern IntPtr LocalFree(IntPtr p);
    static void BootTests(){
        // A service may start before both NIC initialization and cluster promotion.
        var c=C();
        var host=new Fake(c);
        host.s.Active=false;
        host.s.Cards[0].Up=false;
        var service=new Switcher(new Plan(c),x=>new Engine(x,host,host),host.Read,x=>{},x=>{});
        Action<long> poll=ms=>service.Tick(ms,()=>false);
        poll(0);poll(12000);
        Ok(host.writes==0 && host.probes==0,"boot waits for disconnected adapter");
        host.s.Cards[0].Up=true;
        poll(16000);poll(180000);
        Ok(host.writes==0 && host.probes==0,"standby stays passive even after three minutes");
        host.s.Active=true;poll(181000);poll(185999);
        Ok(host.adds==0,"late trigger still needs five seconds");
        poll(186000);poll(187000);
        Ok(host.adds==1 && service.ActiveEngine.Ready,"late trigger mounts with no interactive client");
        poll(196000);
        Ok(host.fresh==1 && host.adds==1,"background renewal after boot");
        host.s.Active=false;poll(197000);
        Ok(!service.ActiveEngine.Owned && host.removes==1,"release when trigger disappears after boot");
    }
    static void Run(){
        InstallTests.Run(Ok,Fail);
        BootTests();
        Ok(Setup.AutomaticCommand(ProxySetup.Name)=="config VipFollowerProxy start= auto","enabled proxy starts without delay");
        Ok(Setup.AutomaticCommand(App.Name)=="config VipFollower start= auto","upgrade changes start type only");
        Ok(Setup.IsDelayed(2,1) && !Setup.IsDelayed(2,0) && !Setup.IsDelayed(3,1) && !Setup.IsDelayed(4,1),
            "only delayed automatic services qualify for upgrade");
        Ok(!Setup.CanManage("1.2.1.0") && !Setup.CanManage("1.3.0.0") &&
            Setup.CanManage(typeof(App).Assembly.GetName().Version.ToString()),"old manager never opens incompatible settings");
        SwitchTests.Run(Ok);
        OutboundTests.Run(Ok,Fail,C());
        string exe=@"C:\Program Files\VipFollower\VipFollower.exe";
        int argc;
        var argv=CommandLineToArgvW("sc.exe "+Setup.CreateCommand(exe),out argc);
        try{ Ok(argc==9 && Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size*4))=="\""+exe+"\" --service"
            && Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size*6))=="auto","service path quoting and non-delayed automatic startup");}
        finally{LocalFree(argv);}
        string home=System.IO.Path.GetDirectoryName(exe);
        string image=ServiceImage.NewPath(home);
        Ok(ServiceImage.Root(image)==home && ServiceImage.Root(exe)==home,"shared data directory on clean install and upgrade");
        foreach(bool proxy in new[]{false,true}){
            argv=CommandLineToArgvW("sc.exe "+Setup.ChangeImageCommand(image,proxy),out argc);
            try{
                Ok(argc==5 && Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size))=="config" &&
                    Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size*2))==(proxy?"VipFollowerProxy":"VipFollower") &&
                    Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size*3))=="binPath=" &&
                    Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,IntPtr.Size*4))=="\""+image+"\" "+(proxy?"--proxy":"--service"),
                    "service update preserves quoted Program Files path and mode");
            }finally{LocalFree(argv);}
        }
        var ca=C();var cb=Settings.Parse(ca.Pack());cb.Card=Guid.NewGuid().ToString();cb.Local="10.80.6.24";
        var aHost=new Fake(ca);var bHost=new Fake(cb);
        var aEngine=new Engine(ca,aHost,aHost);var bEngine=new Engine(cb,bHost,bHost);
        bHost.s.Active=false;
        foreach(var t in new[]{0,6000,9000}){Tick(aEngine,t);Tick(bEngine,t);}
        Ok(aEngine.Owned&&!bEngine.Owned,"two-node startup");
        aHost.s.Active=false;bHost.s.Active=true;
        foreach(var t in new[]{11000,17000,20000}){Tick(aEngine,t);Tick(bEngine,t);}
        Ok(!aEngine.Owned && bEngine.Owned && aHost.removes==1,"A to B");
        var restarted=new Engine(cb,bHost,bHost);
        Tick(restarted,22000);Tick(restarted,29000);Ok(!restarted.Owned && bHost.removes==0,"ignore residual address after process crash");
        bHost.current=null;Tick(restarted,62000);Tick(restarted,68000);Ok(restarted.Owned,"reacquire after simulated expiry");
        bHost.s.Active=false;aHost.s.Active=true;
        foreach(var t in new[]{71000,77000,82000}){Tick(restarted,t);Tick(aEngine,t);}
        Ok(aEngine.Owned && !restarted.Owned,"B to A");
        for(long tick=83000;tick<3683000;tick+=1500){
            Tick(aEngine,tick);
            if(Follower.TryPublish(()=>{throw new System.IO.IOException("simulated status lock");}))throw new Exception("status failure not detected");
        }
        Ok(aEngine.Owned && aHost.adds==2 && aHost.fresh>300, "1 simulated hour with locked status file, no extra releases");
        Ok(!Follower.TryPublish(()=>{throw new UnauthorizedAccessException();}) && Follower.TryPublish(()=>{}),"status access failure and recovery");
        aEngine.Release();

        var c=C();
        Ok(Settings.Parse(c.Pack()).Pack()==c.Pack(),"config roundtrip");
        Ok(Settings.Mask(23)=="255.255.254.0" && Settings.MaskBits("/24")==24 && Settings.MaskBits("255.255.255.192")==26,"custom mask");
        Fail(()=>Settings.MaskBits("255.0.255.0"),"non-contiguous");
        foreach(string ip in new[]{"127.0.0.1","169.254.1.1","224.0.0.1","10.80.6.0","10.80.6.255","10.80.6.23","10.80.9.1","10.80.6.256","10.0.1",""}){
            var bad=C();bad.Target=ip;Fail(()=>bad.Check(),"reject "+ip);
        }
        c.Gateway="10.80.7.1";Fail(()=>c.Check(),"invalid gateway"); c.Gateway=c.Target;Fail(()=>c.Check(),"gateway equals VIP");
        c=C();c.Bits=22;Fail(()=>c.Check(),"too broad");
        c=C();c.Trigger=c.Target;Fail(()=>c.Check(),"VIP loop");
        c=C();c.Live=false;c.Gateway="10.80.6.1";
        Fake f=new Fake(c);Engine e=new Engine(c,f,f);Tick(e,0);Tick(e,9000);e.Release();Ok(f.writes==0&&f.routes==0&&f.probes==0,"preview never writes/probes");
        c=C();f=new Fake(c);e=new Engine(c,f,f);
        f.s.Active=false;Tick(e,0);Tick(e,8000);Ok(f.adds==0,"standby");
        f.s.Active=true;Tick(e,9000);Tick(e,12000);Ok(f.adds==0,"startup hold");
        Tick(e,15000);Tick(e,16500);Tick(e,26000);Ok(f.adds==1 && f.fresh==1 && f.routes==0,"acquire renew blank gateway");
        f.s.Active=false;Tick(e,27000);e.Release();Ok(f.removes==1 && !e.Owned,"handover release idempotent");
        f=new Fake(c);e=new Engine(c,f,f);
        Tick(e,0);Tick(e,5000);Tick(e,6000);
        f.s.Active=false;Tick(e,7000);f.s.Active=true;Tick(e,8000);Tick(e,12999);
        Ok(!e.Owned && f.probes==1,"fast failback still requires a fresh stability window");
        Tick(e,13000);Ok(e.Owned && f.adds==2 && f.probes==2,"fast failback after 5s, fresh conflict check");
        foreach(int code in new[]{1237,170,1460}){
            f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,5000);Tick(e,6000);
            f.readError=code;Tick(e,15000);
            Ok(!e.Ready && e.Owned && f.removes==0 && f.fresh==0,"transient lookup skips writes "+code);
            Tick(e,16000);Ok(e.Ready && f.fresh==1 && f.removes==0,"recover after address read "+code);
        }
        f.readError=1237;Tick(e,26000);f.s.Active=false;Tick(e,27000);
        Ok(!e.Owned && f.removes==1 && f.fresh==1,"trigger loss during lookup retry releases owned address");
        f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,5000);f.readError=1237;Tick(e,15000);
        var external=f.current.Value;external.Stamp++;f.current=external;Tick(e,16000);
        Ok(!e.Owned && f.removes==0 && f.fresh==0,"lookup recovery rechecks ownership");
        f=new Fake(c);f.used=true;e=new Engine(c,f,f);Tick(e,0);Tick(e,5500);Ok(f.probes==1 && f.writes==0,"ARP conflict");
        f.used=false;Tick(e,20499);Ok(f.probes==1 && !e.Owned,"ARP conflict retains 15s cooldown");
        Tick(e,20500);Ok(f.probes==2 && e.Owned,"retry after real ARP conflict");
        f=new Fake(c);e=new Engine(c,f,f);f.current=new Row{Stamp=5};Tick(e,0);Tick(e,9999);e.Release();Ok(f.writes==0,"foreign IP left alone");
        f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);var r=f.current.Value;r.Stamp++;f.current=r;e.Release();Ok(f.removes==0,"externally replaced IP");
        f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);r=f.current.Value;r.Dad=2;f.current=r;Tick(e,8000);Ok(f.removes==1,"DAD conflict cleanup");
        f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);f.s.Cards[0].Up=false;Tick(e,7300);Ok(f.removes==1,"link loss");
        f=new Fake(c);e=new Engine(c,f,f);f.s.Cards[0].Dhcp=true;Tick(e,0);Tick(e,6000);Ok(f.writes==0,"DHCP guard");
        f=new Fake(c);e=new Engine(c,f,f);f.s.Cards[0].Id="replaced";Tick(e,0);Tick(e,6000);Ok(f.writes==0,"adapter GUID guard");
        f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);int calls=0;e.Tick(6000,()=>++calls>1);Ok(f.adds==0,"stop while probing");
        c.Gateway="10.80.6.1";f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);Tick(e,8000);Tick(e,19000);
        Ok(f.routes==2 && f.route.HasValue,"gateway create renew");e.Release();Ok(f.routes==3&&!f.route.HasValue&&f.removes==1,"stop deletes own route and IP");
        f=new Fake(c);f.route=new Route{Metric=10};e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);Tick(e,8000);e.Release();Ok(f.routes==0 && f.route.HasValue,"preserve existing route");
        f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);Tick(e,8000);f.route=new Route{Metric=20};e.Release();Ok(f.routes==1 && f.route.HasValue,"externally modified route");
        c=C();c.Lease=300;c.Interval=20;c.Gateway="10.80.6.1";
        var restored=Settings.Parse(c.Pack());
        Ok(restored.Lease==300 && restored.Interval==20,"lease 300/20 saved");
        var legacy=Settings.Parse(string.Join("|",c.Pack().Split('|').Take(8)));
        Ok(legacy.Lease==45 && legacy.Interval==10,"legacy 8 fields compatible");
        c.Interval=101;Fail(()=>c.Check(),"invalid ratio");
        c.Interval=1;Fail(()=>c.Check(),"short interval");
        c.Interval=20;c.Lease=3601;Fail(()=>c.Check(),"oversized lease");
        c.Lease=300;f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);Tick(e,7000);
        Tick(e,25000);Ok(f.current.Value.Valid==300 && f.fresh==0 && f.routeLease==300,"IP and route obey custom lease and wait");
        f.failIp=3;Tick(e,26000);Tick(e,26500);Ok(f.fresh==1 && e.Owned && f.removes==0,"retry backoff 1s");
        Tick(e,27000);Tick(e,28500);Ok(f.fresh==2 && e.Owned,"retry backoff 2s");
        Tick(e,29000);Tick(e,32500);Ok(f.fresh==3 && e.Owned,"retry backoff 4s");
        Tick(e,33000);Ok(f.newLease==300 && f.fresh==4 && e.FailedRenewals==3 && e.Recovered==1 && f.removes==0,"renew succeeds without delete");
        f.failRoute=1;Tick(e,53000);Ok(e.Owned && e.FailedRenewals==4 && f.newLease==300,"route renewal failure keeps VIP");
        Tick(e,54000);Ok(e.Recovered==2 && f.removes==0 && f.routeLease==300,"route recovers");
        f.failIp=8;Tick(e,73000);f.s.Active=false;Tick(e,73500);
        Ok(!e.Owned && f.removes==1 && !f.route.HasValue,"retry cannot override handoff");
        c=C();f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);f.failIp=1000;
        for(int t=16000;t<=31000;t+=1000)Tick(e,t);
        Ok(f.fresh==5 && e.Owned,"retry reaches 5s cap");
        r=f.current.Value;r.Stamp++;f.current=r;Tick(e,32000);
        Ok(!e.Owned && f.removes==0 && f.fresh==5,"retry must verify same address");
        c=C();f=new Fake(c);e=new Engine(c,f,f);Tick(e,0);Tick(e,6000);f.failIp=10;Tick(e,16000);
        f.current=null;Tick(e,18000);Ok(!e.Owned && f.removes==0 && f.adds==1,"expiry does not force takeover");
        c=C();c.Lease=300;c.Interval=10;f=new Fake(c);e=new Engine(c,f,f);
        for(long t=0;t<=86400000L;t+=1000){
            if(f.current.HasValue){r=f.current.Value;r.Valid--;f.current=r.Valid==0?(Row?)null:r;}
            if(t==100000L || t==53000000L)f.failIp=2;
            Tick(e,t);
        }
        Ok(e.Owned && f.removes==0 && f.adds==1 && e.FailedRenewals==4 && e.Recovered==2 && f.fresh>8600,"24h simulated countdown and transient errors");
        string file=System.IO.Path.Combine(Environment.CurrentDirectory,"rotation-"+Guid.NewGuid().ToString("N")+".log");
        try{
            for(int i=0;i<710;i++)App.AppendLog(file,i.ToString()+new string('测',1800));
            Ok(new System.IO.FileInfo(file).Length<=524288 && new System.IO.FileInfo(file+".old").Length<=524288 &&
            App.Read(file).Contains("709测") && !System.IO.File.Exists(file+".old.old"),"log rotation UTF8 byte cap and latest message");
        }finally{System.IO.File.Delete(file);System.IO.File.Delete(file+".old");}
        Ok(Marshal.SizeOf(typeof(Row))==80 && Marshal.SizeOf(typeof(Route))==104,"x64 structure sizes");
        var snap=new WinHost().Read(null);int checkedRows=0,checkedRoutes=0;
        foreach(var a in snap.Cards.Where(i=>i.Up)){
            var row=WinHost.Lookup(a.Id,a.IP);
            Ok(row.HasValue && row.Value.Bits==a.Bits && row.Value.Dad==4 && row.Value.Stamp!=0 && row.Value.Luid!=0,"native read-only IPv4 lookup");
            if(checkedRows==0 && !snap.LocalIPs.Contains("192.0.2.251")){
                Ok(!WinHost.Lookup(a.Id,"192.0.2.251").HasValue,"native missing IP - read only");
                Ok(!new NativeRoutes().Read(row.Value.Luid,"192.0.2.251").HasValue,"native missing route - read only");
            }
            checkedRows++;
            var nic=NetworkInterface.GetAllNetworkInterfaces().First(x=>x.Id==a.Id);
            foreach(var gw in nic.GetIPProperties().GatewayAddresses.Where(x=>x.Address.GetAddressBytes().Length==4)){
                var rt=new NativeRoutes().Read(row.Value.Luid,gw.Address.ToString());
                Ok(rt.HasValue && rt.Value.Family==2 && rt.Value.NextFamily==2 && rt.Value.Bits==0 && rt.Value.Protocol>0,"native read-only gateway lookup");
                checkedRoutes++;
            }
        }
        Console.WriteLine("native rows "+checkedRows+" routes "+checkedRoutes);
        Application.EnableVisualStyles();
        using(var dialog=new RelayDialog("")){
            Ok(!dialog.EnabledRule.Checked && !dialog.Editor.Enabled,"dialog default off");
            dialog.EnabledRule.Checked=true;
            Ok(dialog.Editor.Enabled,"dialog manual enable");
            dialog.EnabledRule.Checked=false;
            dialog.StartPosition=FormStartPosition.Manual;dialog.ShowInTaskbar=false;dialog.Location=new Point(-30000,-30000);dialog.Opacity=0;dialog.Show();Application.DoEvents();
            using(var b=new Bitmap(dialog.Width,dialog.Height)){dialog.DrawToBitmap(b,new Rectangle(0,0,b.Width,b.Height));b.Save("proxy.png");}
        }
        using(var form=new PanelForm(false)){
            form.StartPosition=FormStartPosition.Manual;form.ShowInTaskbar=false;form.Location=new Point(-30000,-30000);form.Opacity=0;form.Show();Application.DoEvents();
            using(var b=new Bitmap(form.Width,form.Height)){
                form.DrawToBitmap(b,new Rectangle(0,0,b.Width,b.Height));b.Save("test.png");
            }
            Ok(form.Controls.Count>4,"headless form construction");
        }
        Console.WriteLine(passed+" assertions passed");
    }
    [STAThread] public static int Main(string[] args){try{if(args.Length==1 && args[0]=="--hold-image")return InstallTests.HoldImage();if(args.Length==1)OutboundTests.Pressure(int.Parse(args[0]));else Run();return 0;}catch(Exception e){Console.WriteLine(e.ToString());return 1;}}
}
}
