using System;
using System.Threading;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Net;
using System.Diagnostics;
[assembly:System.Reflection.AssemblyTitle("VIP Web Check")]
[assembly:System.Reflection.AssemblyProduct("VIP Follower")]
[assembly:System.Reflection.AssemblyDescription("TCP 长连接与虚拟 IP 稳定性测试")]
[assembly:System.Reflection.AssemblyVersion("1.2.1.0")]
namespace LocalCheck {
sealed class Session:IDisposable {
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly Watch card;
    readonly Thread thread;
    readonly Page page;
    readonly Pressure pressure;
    readonly ReportFile file;
    public readonly Audit Data;
    public volatile bool Finished;
    public volatile string Problem="";
    public string Url{get{return page.Url;}}
    public string FilePath{get{return file.FileName;}}
    public Session(Watch w,int count,int delay,string dir){
        card=w;
        if(!IPAddress.IsLoopback(w.IP) && !Watch.IsVip(w.Read()))throw new Exception("地址已变更，请刷新重选。");
        file=new ReportFile(dir);
        Data=new Audit(w.IP,count,delay);
        page=new Page(w.IP);
        try{
            file.Save(Data.Html(false));
            pressure=new Pressure(w.IP,Data);
            thread=new Thread(Monitor){IsBackground=true};thread.Start();
        }catch{
            if(pressure!=null)pressure.Dispose();page.Dispose();throw;
        }
    }
    void Save(bool final){
        try{file.Save(Data.Html(final));Problem="";}
        catch(Exception e){Problem="报告写入失败 · "+e.Message;}
    }
    void Monitor(){
        try{
            double next=60;
            while(!stop.WaitOne(0) && Data.Elapsed<86400){
                double begin=Data.Elapsed;
                Info? row=null;bool ok=false;string err="";
                try{
                    if(!Data.Loop){
                        var r=card.Read();
                        if(!Watch.IsVip(r))throw new Exception("没有检测到对应临时地址");
                        row=r;
                    }
                    ok=page.Check();
                    if(!ok)err="HTTP 地址不匹配";
                }catch(Exception e){err=e.Message;}
                Data.Observe(row,ok,err);
                if(Data.Elapsed>=next){Save(false);next=Data.Elapsed+60;}
                var timeout=Math.Min(86400-Data.Elapsed,begin+2-Data.Elapsed);
                if(stop.WaitOne((int)Math.Max(1,Math.Ceiling(timeout*1000))))break;
            }
        }finally{
            Data.Freeze();pressure.Dispose();page.Dispose();Save(true);Finished=true;
        }
    }
    public void RequestStop(){stop.Set();}
    public void Dispose(){stop.Set();thread.Join();stop.Dispose();}
}
class Window:Form {
    ComboBox address=new ComboBox();
    NumericUpDown count,delay;
    Button scan,run,open,show,folder;
    Label[] labels=new Label[5];Label saved;
    TextBox url=new TextBox();
    Session session;
    string lastFile;
    System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=700};
    Color ink=Color.FromArgb(23,43,66),teal=Color.FromArgb(0,109,96),muted=Color.FromArgb(74,96,112);
    Label Line(Control p,string text,int x,int y,int w,int size,Color color,bool bold=false){
        var t=new Label{Text=text,Font=new Font("Microsoft YaHei UI",size,bold?FontStyle.Bold:FontStyle.Regular),ForeColor=color,AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft};
        t.SetBounds(x,y,w,32);p.Controls.Add(t);return t;
    }
    Button Btn(string text,int x,int y,int w,EventHandler f,bool primary=false){
        var b=new Button{Text=text,FlatStyle=FlatStyle.Flat,Cursor=Cursors.Hand,Font=new Font("Microsoft YaHei UI",10,FontStyle.Bold)};
        b.SetBounds(x,y,w,36);b.FlatAppearance.BorderColor=primary?teal:Color.FromArgb(195,212,218);
        b.BackColor=primary?teal:Color.White;b.ForeColor=primary?Color.White:ink;
        b.Click+=f;b.EnabledChanged+=delegate{b.BackColor=b.Enabled && primary?teal:Color.White;};Controls.Add(b);return b;
    }
    NumericUpDown Number(int x,int min,int max,int val,int step){
        var n=new NumericUpDown{Minimum=min,Maximum=max,Value=val,Increment=step,Font=new Font("Consolas",13),ForeColor=ink};
        n.SetBounds(x,145,150,30);Controls.Add(n);return n;
    }
    void Launch(string s){try{Process.Start(new ProcessStartInfo(s){UseShellExecute=true});}catch(Exception ex){MessageBox.Show(ex.Message);}}
    public Window(){
        Text="VIP Follower  1.2.1    /    稳定性测试";StartPosition=FormStartPosition.CenterScreen;FormBorderStyle=FormBorderStyle.FixedSingle;
        MaximizeBox=false;AutoScaleMode=AutoScaleMode.None;ClientSize=new Size(756,604);BackColor=Color.White;Font=new Font("Microsoft YaHei UI",10);
        var head=new Panel{BackColor=ink};head.SetBounds(0,0,756,89);Controls.Add(head);
        Line(head,"24 小时稳定性测试",24,11,334,17,Color.White,true);
        Line(head,"TCP 长连接   /   HTTP   /   地址续期",434,12,320,11,Color.FromArgb(142,233,215));
        Line(head,"仅在本机收发。每分钟更新报告，运行满 24 小时自动结束，提前停止会保存部分结果。",26,47,706,10,Color.White);
        Line(this,"测试地址",24,103,215,10,ink,true);
        Line(this,"并发连接数",398,103,150,10,ink,true);Line(this,"发送间隔（毫秒）",577,103,165,10,ink,true);
        count=Number(400,1,32,4,1);delay=Number(578,100,10000,500,100);
        address.DropDownStyle=ComboBoxStyle.DropDownList;address.Font=new Font("Microsoft YaHei UI",11);address.SetBounds(25,144,246,33);Controls.Add(address);
        scan=Btn("刷新",281,141,92,delegate{Scan();});
        run=Btn("开始测试",24,195,163,delegate{
            if(session==null)StartTest();else{session.RequestStop();run.Text="停止中…";run.Enabled=false;}
        },true);
        var msg=Line(this,"",202,197,530,10,muted);
        address.SelectedIndexChanged+=delegate{var w=address.SelectedItem as Watch;msg.Text=w!=null && IPAddress.IsLoopback(w.IP)?"回环演练仅检查本机收发，不验证虚拟地址续期。":"请核对虚拟地址，测试时保持电脑唤醒。";};
        var p=new Panel{BackColor=Color.FromArgb(240,246,248)};p.SetBounds(24,250,708,198);Controls.Add(p);
        for(int i=0;i<5;i++)labels[i]=Line(p,"",12,7+i*37,685,i==0?11:10,i==0?teal:ink,i==0);
        labels[0].Text="等待开始";labels[1].Text="HTTP 每 2 秒检查一次，TCP 逐条校验 256 字节回包。";
        labels[2].Text="支持 1 至 32 路连接，发送间隔 100 至 10000 毫秒。";
        labels[3].Text="断线后自动重连，报告按小时记录结果。";
        labels[4].Text="如果主程序已挂载 IP，点刷新后选择目标地址。";
        url.ReadOnly=true;url.Font=new Font("Consolas",10);url.SetBounds(25,477,538,29);Controls.Add(url);
        open=Btn("打开测试网页",577,469,155,delegate{if(session!=null)Launch(session.Url);});
        show=Btn("查看报告",24,522,154,delegate{if(File.Exists(lastFile))Launch(lastFile);else MessageBox.Show("尚未保存报告。");});
        folder=Btn("报告目录",191,522,124,delegate{try{Directory.CreateDirectory(ReportFile.Folder);Launch(ReportFile.Folder);}catch(Exception ex){MessageBox.Show(ex.Message);}});
        saved=Line(this,"保留最近 7 份自动报告，重要结果请另存。",329,524,409,9,muted);
        Line(this,"关闭本窗口将结束本次测试，不会停止虚拟 IP 服务。",24,564,702,9,muted);
        open.Enabled=show.Enabled=false;
        timer.Tick+=delegate{Render();};
        FormClosed+=delegate{timer.Stop();if(session!=null)session.Dispose();};
        Scan();
    }
    void Scan(){
        address.Items.Clear();
        try{foreach(var a in Watch.Find())address.Items.Add(a);}catch(Exception ex){labels[4].Text=ex.Message;}
        address.Items.Add(new Watch{IP=IPAddress.Loopback});
        address.SelectedIndex=0;
    }
    void StartTest(){
        try{
            var w=(Watch)address.SelectedItem;
            session=new Session(w,(int)count.Value,(int)delay.Value,ReportFile.Folder);
            lastFile=session.FilePath;url.Text=session.Url;
            address.Enabled=scan.Enabled=count.Enabled=delay.Enabled=false;run.Text="停止并保存";open.Enabled=show.Enabled=true;
            timer.Start();Render();
        }catch(Exception ex){MessageBox.Show(this,ex.Message,Text);}
    }
    void Render(){
        if(session==null)return;
        bool done=session.Finished;
        var lines=session.Data.Lines(done);
        for(int i=0;i<labels.Length;i++)labels[i].Text=lines[i];
        saved.ForeColor=session.Problem==""?muted:Color.Maroon;
        saved.Text=session.Problem!=""?session.Problem:done?"报告已保存。自动保留最近 7 份。":"每分钟保存一次，自动保留最近 7 份。";
        if(done){
            timer.Stop();session.Dispose();session=null;run.Text="开始测试";url.Clear();open.Enabled=false;
            run.Enabled=address.Enabled=scan.Enabled=count.Enabled=delay.Enabled=true;
        }
    }
    [STAThread] public static void Main(){
        using(var gate=new Mutex(false,@"Local\VipFollower_Check_v110")){
            try{if(!gate.WaitOne(0)){MessageBox.Show("当前会话已打开检测窗口。");return;}}catch(AbandonedMutexException){}
            try{Application.EnableVisualStyles();Application.Run(new Window());}finally{gate.ReleaseMutex();}
        }
    }
}
}
