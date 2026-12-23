using System;
using System.Net;
using System.Linq;
using System.Net.NetworkInformation;
using System.Drawing;
using System.Windows.Forms;
namespace LocalCheck {
class Test {
    static void Expect(bool v,string s){if(!v)throw new Exception("FAILED: "+s);Console.WriteLine("PASS "+s);}
    [STAThread] public static int Main(string[] args){try{
        if(args.Length>0){
            int seconds=int.Parse(args[0]);
            var dir=System.IO.Path.Combine(Environment.CurrentDirectory,"soak");
            using(var s=new Session(new Watch{IP=IPAddress.Loopback},12,100,dir)){
                System.Threading.Thread.Sleep(seconds*1000);
                s.RequestStop();
                while(!s.Finished)System.Threading.Thread.Sleep(50);
                foreach(var line in s.Data.Lines(true))Console.WriteLine(line);
                var stats=s.Data.Snapshot();
                Console.WriteLine("elapsed={0:F1} tcp={1} connectFail={2} drops={3} reconnects={4} http={5} httpFail={6} gap={7}",s.Data.Elapsed,stats.Pongs,stats.Fail,stats.Drop,stats.Reopen,stats.Good,stats.Bad,stats.Gap);
                Expect(s.Problem=="" && System.IO.File.Exists(s.FilePath) && !stats.Issues && stats.Pongs>seconds*80 && stats.Good>=seconds/3,"timed integrated loopback pressure");
            }
            return 0;
        }
        var m=new Meter();Info r=new Info{Skip=1,Seconds=45,Dad=4,Stamp=5};
        for(int i=0;i<=180;i+=2){r.Seconds=(uint)(45-i%10);m.Record(i,r,true);}
        Expect(m.Good==91 && m.Renew==18 && m.Replaced==0 && m.Gaps==0 && m.Result(180).StartsWith("本机抽样正常"),"renewal counting - simulation");
        m.Record(182,null,false);r.Stamp=9;m.Record(195,r,true);
        Expect(m.Gaps==1 && m.Replaced==1 && m.Bad==1 && m.Result(195).StartsWith("发现"),"gap plus rebuild and failure");
        int count=0;
        foreach(var n in NetworkInterface.GetAllNetworkInterfaces().Where(x=>x.OperationalStatus==OperationalStatus.Up && x.Supports(NetworkInterfaceComponent.IPv4))){
            var p=n.GetIPProperties();
            foreach(var ip in p.UnicastAddresses.Where(i=>i.Address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork && i.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred && !IPAddress.IsLoopback(i.Address))){
                var w=new Watch{IP=ip.Address,Index=(uint)p.GetIPv4Properties().Index};
                var row=w.Read();if(row.Dad==4 && row.Stamp!=0)count++;
            }
        }
        Console.WriteLine("Read-only local entries: "+count);
        using(var page=new Page(IPAddress.Loopback)){
            for(int i=0;i<12;i++)if(!page.Check())throw new Exception("HTTP check failed");
            Expect(true,"12/12 loopback HTTP requests with endpoint verification");
        }
        double time=0;var sim=new Audit(IPAddress.Parse("192.0.2.14"),1,2000,()=>time);
        sim.Connected(false);
        for(int i=0;i<86400;i+=2){
            time=i;r.Seconds=(uint)(300-i%10);sim.Observe(r,true,"");sim.RoundTrip(0.4);
        }
        time=86400;sim.Freeze();string report=sim.Html(true);
        Expect(report.Contains("模拟时钟") && report.Contains("23 – 24 h") && report.Contains("24 小时本机采样未发现异常") && sim.Snapshot().Good==43200 && sim.Snapshot().Renew==8639,"24 hourly sections simulated, 43,200 HTTP samples");
        sim.Failure(true,"<bad>");Expect(sim.Html(true).Contains("&lt;bad&gt;") && sim.Snapshot().Drop==1,"HTML escaped event");
        time=0;
        var late=new Audit(IPAddress.Loopback,1,500,()=>time);
        time=20;late.Observe(null,true,"");
        Expect(late.Snapshot().Gap==1 && late.Html(true).Contains("检测到异常"),"startup sampling gap detected");
        time=0;var boundary=new Audit(IPAddress.Loopback,1,500,()=>time);
        time=5;boundary.Observe(null,true,"");time=10;boundary.Freeze();
        Expect(boundary.Snapshot().Gap==0,"exactly five seconds is not a gap");
        time=0;var sparse=new Audit(IPAddress.Loopback,1,500,()=>time);
        sparse.Connected(false);
        for(int i=0;i<86400;i+=2){
            time=i;sparse.Observe(null,true,"");
            if(i%3600==0)sparse.RoundTrip(0.1);
        }
        time=86400;sparse.Freeze();
        Expect(sparse.Lines(true)[0].Contains("TCP 回包覆盖不足") && sparse.Html(true).Contains("TCP 样本不足"),"24 TCP pongs are insufficient for a whole day");
        time=0;var dual=new Audit(IPAddress.Loopback,2,2000,()=>time);
        dual.Connected(false);dual.Connected(false);
        for(int i=0;i<86400;i+=2){
            time=i;dual.Observe(null,true,"");if(i!=86398)dual.RoundTrip(0.2);
        }
        time=86400;
        Expect(dual.Lines(true)[0].Contains("TCP 回包覆盖不足"),"low coverage in one hour accounts for concurrency");
        dual.RoundTrip(0.2);dual.Freeze();
        Expect(dual.Lines(true)[0].Contains("回环测试未发现异常"),"coverage threshold uses the configured interval");
        var ad=new Audit(IPAddress.Loopback,3,100);
        using(var stress=new Pressure(IPAddress.Loopback,ad)){
            System.Threading.Thread.Sleep(600);
            System.Threading.Interlocked.Exchange(ref stress.forceReset,1);
            System.Threading.Thread.Sleep(2200);
        }
        var st=ad.Snapshot();
        Expect(st.Drop==1 && st.Reopen==1 && st.Pongs>20,"persistent echo with injected disconnect and recovery");
        Expect(ad.Html(true).Contains("不足 24 小时") && ad.Html(true).Contains("未验证虚拟 IP"),"partial loopback report explicitly labeled");
        var folder=System.IO.Directory.CreateDirectory(System.IO.Path.Combine(Environment.CurrentDirectory,"reports-"+Guid.NewGuid().ToString("N")));
        var files=new System.Collections.Generic.List<string>();
        try{
            for(int i=0;i<11;i++){
                var output=new ReportFile(folder.FullName);
                files.Add(output.FileName);
                output.Save(ad.Html(false));output.Save(ad.Html(true));
            }
            Expect(folder.GetFiles().Length==7 && files.Count(x=>System.IO.File.Exists(x))==7 && System.IO.File.Exists(files.Last()),"rolling 7 HTML reports");
        }finally{
            foreach(var path in files)System.IO.File.Delete(path);
            folder.Delete(false);
        }
        Expect(Watch.IsVip(new Info{Seconds=300,Skip=1,Stamp=1}) && !Watch.IsVip(new Info{Seconds=uint.MaxValue,Skip=1,Stamp=1}),"recognize configurable lease, exclude permanent IP");
        Application.EnableVisualStyles();
        using(var f=new Window()){
            f.StartPosition=FormStartPosition.Manual;f.ShowInTaskbar=false;f.Location=new Point(-30000,-30000);f.Opacity=0;f.Show();Application.DoEvents();
            // Keep the published screenshot independent of the host's VIPs.
            var picker=f.Controls.OfType<ComboBox>().Single();
            picker.SelectedItem=picker.Items.Cast<Watch>().Single(w=>w.IP.Equals(IPAddress.Loopback));
            Application.DoEvents();
            Expect(picker.Text.Contains("127.0.0.1"),"documentation screenshot uses loopback");
            using(var b=new Bitmap(f.Width,f.Height)){f.DrawToBitmap(b,new Rectangle(0,0,b.Width,b.Height));b.Save("web.png");}
            Expect(f.Controls.Count>6,"headless form");
        }
        return 0;
    }catch(Exception e){Console.WriteLine(e.ToString());return 1;}}
}
}
