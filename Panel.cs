using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.ServiceProcess;
using System.Windows.Forms;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
namespace Vip {
public class PanelForm:Form {
    readonly Color ink=Color.FromArgb(23,43,66), muted=Color.FromArgb(76,97,115), teal=Color.FromArgb(0,110,104);
    ComboBox card; TextBox trigger,target,mask,gw; Label status,summary,badge,notice,where;
    Button apply,remove,refresh,logs,start,stop,restart,proxy,health;
    string loadedTarget;
    bool waiting; CheckBox live;
    NumericUpDown lease,interval;
    NumericUpDown Seconds(Control c,int x,int min,int max,int value){
        var n=new NumericUpDown{Minimum=min,Maximum=max,Value=value,Font=new Font("Consolas",12),ForeColor=ink};
        n.SetBounds(x,302,108,28);c.Controls.Add(n);return n;
    }
    bool busy,exists,loading;
    Timer clock=new Timer();
    Label TextAt(Control c,string text,int x,int y,int w,int h,float size,Color color,bool bold=false){
        var l=new Label{Text=text,ForeColor=color,Font=new Font("Microsoft YaHei UI",size,bold?FontStyle.Bold:FontStyle.Regular),AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false};
        l.SetBounds(x,y,w,h); c.Controls.Add(l);return l;
    }
    Button Btn(Control c,string text,int x,int y,int w,int h,bool primary,EventHandler action){
        var b=new Button{Text=text,BackColor=primary?teal:Color.White,ForeColor=primary?Color.White:ink,FlatStyle=FlatStyle.Flat,Cursor=Cursors.Hand,Font=new Font("Microsoft YaHei UI",10,FontStyle.Bold)};
        b.FlatAppearance.BorderSize=primary?0:1;b.FlatAppearance.BorderColor=Color.FromArgb(204,215,224);
        b.SetBounds(x,y,w,h);c.Controls.Add(b);b.Click+=action;return b;
    }
    TextBox Field(Control c,string label,int x,int y,int w){
        TextAt(c,label,x,y,w,26,10,ink,true);
        TextBox t=new TextBox{Font=new Font("Consolas",13),ForeColor=ink,MaxLength=15};
        t.SetBounds(x,y+32,w,32); c.Controls.Add(t);return t;
    }
    internal PanelForm(bool installed){
        AutoScaleMode=AutoScaleMode.None; ClientSize=new Size(736,704); Text="VIP Follower  ·  虚拟 IP 管理";
        StartPosition=FormStartPosition.CenterScreen; FormBorderStyle=FormBorderStyle.FixedSingle;MaximizeBox=false;
        Font=new Font("Microsoft YaHei UI",10);BackColor=Color.FromArgb(240,245,248);
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        var top=new Panel{BackColor=ink};top.SetBounds(0,0,736,114);Controls.Add(top);
        TextAt(top,"VIP Follower",26,12,230,38,19,Color.White,true);
        TextAt(top,"虚拟 IP 跟随服务    /    IPv4",253,18,330,32,10,Color.FromArgb(190,215,227));
        badge=TextAt(top,"",563,17,146,29,10,Color.FromArgb(122,237,212),true);badge.TextAlign=ContentAlignment.MiddleRight;
        status=TextAt(top,"",28,52,685,29,10,Color.White);
        summary=TextAt(top,"",28,80,685,23,9,Color.FromArgb(192,212,228));
        var body=new Panel{BackColor=Color.White};body.SetBounds(22,129,692,395);Controls.Add(body);
        TextAt(body,"本机 IP   /   选择要挂载虚拟 IP 的网卡",22,12,610,29,10,ink,true);
        card=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Font=new Font("Microsoft YaHei UI",11),ForeColor=ink,DropDownWidth=646};
        card.SetBounds(24,47,535,32);body.Controls.Add(card);
        refresh=Btn(body,"刷新",568,46,98,32,false,delegate{TryLoad(true);});
        trigger=Field(body,"跟随的 IP   ·   如 Rose 活动 IP",24,92,306);
        target=Field(body,"要生成的虚拟 IP",356,92,310);
        TextAt(body,"仅在此地址已在本机就绪时接管。",23,155,323,24,9,muted);
        TextAt(body,"填写网管预留的同网段空闲地址。",355,155,320,24,9,muted);
        mask=Field(body,"子网掩码",24,190,306);gw=Field(body,"默认网关   ·   可选",356,190,310);
        TextAt(body,"自动带入，可填 255.255.255.0 或 /24。",23,253,327,26,9,muted);
        TextAt(body,"留空不改路由。填写后作为备用网关。",355,253,321,26,9,muted);
        TextAt(body,"IP 有效期（秒）",22,276,235,24,10,ink,true);
        TextAt(body,"续期间隔（秒）",355,276,250,24,10,ink,true);
        lease=Seconds(body,24,30,3600,45);interval=Seconds(body,356,2,600,10);
        TextAt(body,"30 – 3600",146,301,160,26,9,muted);
        TextAt(body,"最多为有效期的 1/3",478,301,190,26,9,muted);
        live=new CheckBox{Text="启用实际挂载",Font=new Font("Microsoft YaHei UI",11,FontStyle.Bold),ForeColor=ink};
        live.SetBounds(24,347,162,30);body.Controls.Add(live);
        notice=TextAt(body,"",192,337,482,48,9,muted);
        card.SelectedIndexChanged+=delegate{if(!loading && card.SelectedItem!=null){var n=(CardInfo)card.SelectedItem;mask.Text=n.Bits>=1&&n.Bits<=30?Settings.Mask(n.Bits):"";gw.Clear();}};
        live.CheckedChanged+=delegate{Buttons();};
        where=TextAt(this,"",23,525,690,27,9,muted);
        start=Btn(this,"启动服务",22,555,150,39,false,delegate{Manage(ServiceAction.Start);});
        stop=Btn(this,"停止服务",183,555,150,39,false,delegate{Manage(ServiceAction.Stop);});
        restart=Btn(this,"重启服务",344,555,150,39,false,delegate{Manage(ServiceAction.Restart);});
        health=Btn(this,"运行健康",507,555,207,39,false,delegate{using(var d=new HealthDialog())d.ShowDialog(this);});
        remove=Btn(this,"卸载服务",22,605,125,45,false,Remove);remove.ForeColor=Color.FromArgb(156,59,54);
        logs=Btn(this,"运行日志",159,605,125,45,false,Logs);
        proxy=Btn(this,"出站代理",296,605,145,45,false,delegate{
            try{using(var d=new RelayDialog(ProxySetup.Read()))d.ShowDialog(this);UpdateStatus();}catch(Exception ex){Error(ex);}
        });
        apply=Btn(this,"安装并预览",454,605,260,45,true,Apply);
        TextAt(this,"1.3.4    /    两台节点分别安装 · 主备仲裁由原热备系统负责",23,659,685,26,9,muted);
        FormClosing+=delegate(object sender,FormClosingEventArgs a){if(busy)a.Cancel=true;};
        exists=installed;TryLoad(false);Buttons();UpdateStatus();
        clock.Interval=2500; clock.Tick+=delegate{if(!busy)UpdateStatus();};clock.Start();
    }
    protected override void Dispose(bool disposing){if(disposing)clock.Dispose();base.Dispose(disposing);}
    void Buttons(){
        if(apply==null)return;
        apply.Text=(exists?"保存并":"安装并")+(live.Checked?"启用跟随":"预览");
        where.Text=(exists?Setup.StartupLabel():"默认开机自动启动")+"   ·   安装位置  "+App.Home;
        notice.Text=live.Checked?"正式模式会修改所选网卡。主备切换期间，现有连接可能中断。":"当前为模拟模式。服务只检查接管条件，不会添加虚拟 IP 或路由。";
        notice.ForeColor=live.Checked?Color.FromArgb(155,74,23):teal;
        lease.Enabled=interval.Enabled=apply.Enabled=refresh.Enabled=card.Enabled=target.Enabled=trigger.Enabled=gw.Enabled=mask.Enabled=live.Enabled=!busy;
        remove.Enabled=logs.Enabled=health.Enabled=proxy.Enabled=exists&&!busy;
        ServiceButtons();
    }
    void ServiceButtons(){
        start.Enabled=stop.Enabled=restart.Enabled=false;
        if(!exists || busy)return;
        try{
            var state=Setup.State();
            start.Enabled=Operations.Allowed(ServiceAction.Start,state);
            stop.Enabled=Operations.Allowed(ServiceAction.Stop,state);
            restart.Enabled=Operations.Allowed(ServiceAction.Restart,state);
        }catch{}
    }
    async void Manage(ServiceAction action){
        if(busy)return;
        string name=action==ServiceAction.Start?"启动":action==ServiceAction.Stop?"停止":"重启";
        try{
            string msg="确认"+name+"本机 VIP Follower 服务？";
            if(action!=ServiceAction.Start)msg+="\n将释放本服务持有的虚拟 IP，现有连接可能中断。";
            if(action==ServiceAction.Stop)msg+="\n开机自启设置不变。";
            else msg+="\n使用已保存的配置，表单中未保存的改动不会生效。";
            if(MessageBox.Show(this,msg,App.Label,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            busy=true;Buttons();status.Text="正在"+name+"服务，请稍候…";
            await Task.Run(()=>Setup.Manage(action));
        }catch(Exception e){Error(e);}
        finally{busy=false;Buttons();UpdateStatus();}
    }
    void TryLoad(bool keep){
        try{
            loading=true;
            CardInfo old=card.SelectedItem as CardInfo;
            Plan p=exists?Plan.Read():null;
            Settings c=p==null?null:p.Display;
            if(!keep && p!=null){loadedTarget=c.Target;waiting=p.Next!=null;}
            var s=new WinHost().Read(null);
            card.Items.Clear();
            foreach(var item in s.Cards)if(c==null || (item.IP!=c.Target && item.IP!=p.Current.Target))card.Items.Add(item);
            var pick=card.Items.Cast<CardInfo>().FirstOrDefault(n=>keep && old!=null?n.Id==old.Id && n.IP==old.IP:c!=null&&n.Id==c.Card&&n.IP==c.Local);
            if(pick!=null)card.SelectedItem=pick;
            if(!keep && c!=null){trigger.Text=c.Trigger;target.Text=c.Target;mask.Text=Settings.Mask(c.Bits);gw.Text=c.Gateway;lease.Value=c.Lease;interval.Value=c.Interval;live.Checked=c.Live;}
        }catch(Exception ex){Error(ex);}finally{loading=false;}
    }
    void UpdateStatus(){
        try{
            if(!exists){badge.Text="未安装";status.Text="选好本机网卡，填写跟随地址和目标地址，即可安装。";summary.Text="首次安装默认使用模拟模式，不改变现有网络。";return;}
            proxy.Text=ProxySetup.Read().StartsWith("on\n",StringComparison.Ordinal)?"出站代理 · 开":"出站代理 · 关";
            var plan=Plan.Read();Settings c=plan.Display;
            ServiceButtons();
            if(waiting && plan.Next==null && loadedTarget!=c.Target && target.Text.Trim()==loadedTarget)TryLoad(false);
            waiting=plan.Next!=null;
            summary.Text=waiting?"换址待确认   ·   "+plan.Current.Target+"   →   "+c.Target+"    |    失败时恢复原配置":"已保存   ·   "+c.Local+"    |    跟随 "+c.Trigger+"    →    "+c.Target+"/"+c.Bits+"    |    网关 "+(c.Gateway==""?"保持原状":c.Gateway);
            var st=Setup.State();
            if(st!=ServiceControllerStatus.Running){
                badge.Text=st==ServiceControllerStatus.Stopped?"已停止":"状态切换中";
                status.Text=st==ServiceControllerStatus.Stopped?"可点击“启动服务”使用已保存的配置。":"请等待服务状态更新。";return;
            }
            badge.Text=c.Live?"正式运行":"模拟运行";
            var now=Channel.Read(Channel.Core);
            status.Text=now!=null?now[0]:(File.Exists(App.Status)?"历史快照 · "+App.Read(App.Status):"等待服务更新状态，请检查日志。");
        }catch(Exception e){status.Text=e.Message;}
    }
    void Error(Exception e){MessageBox.Show(this,e.Message,App.Label,MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    async void Apply(object sender,EventArgs args){
        try{
            CardInfo n=card.SelectedItem as CardInfo;
            if(n==null)throw new Exception("请选择本机的静态 IPv4 地址。");
            Settings c=new Settings{Card=n.Id,Local=n.IP,LocalBits=n.Bits,Trigger=trigger.Text.Trim(),Target=target.Text.Trim(),Gateway=gw.Text.Trim(),Bits=Settings.MaskBits(mask.Text.Trim()),Live=live.Checked,Lease=(int)lease.Value,Interval=(int)interval.Value};
            c.Check();Snapshot s=new WinHost().Read(c);
            string block=s.Block(c); if(block!=null)throw new Exception(block);
            Settings old=exists?Plan.Read().Display:null;
            if(s.LocalIPs.Contains(c.Target) && (old==null||old.Target!=c.Target||old.Card!=c.Card||!old.Live))throw new Exception("该虚拟 IP 已在本机，请选择未占用的 IP。");
            if(old!=null && old.Live && (old.Target==c.Trigger||old.Target==c.Local||old.Target==c.Gateway))throw new Exception("请先将旧配置切回模拟模式，释放旧虚拟 IP。");
            if(c.Live || (old!=null&&old.Live)){
                string prompt=(Plan.ChangesAddress(old,c)?"保存后先验证新地址，通过后释放原地址。失败时恢复原配置，备机将等到接管时验证。切换可能中断现有连接。\n\n":(exists?"保存会重启本跟随服务，现有虚拟 IP 连接可能中断。\n\n":""))+
                    (c.Live?"确认 "+c.Trigger+" 只在本机生效（热备活动节点或单机测试），已预留 "+c.Target+"？\n本工具不负责主备仲裁。":"将退出实际挂载并切换到模拟模式。");
                if(MessageBox.Show(this,prompt,App.Label,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
                if(c.Live && c.Gateway!="" && MessageBox.Show(this,"将为整台服务器添加临时默认路由 0.0.0.0/0，经 "+c.Gateway+"，路由跃点数 5000。可能影响远程连接及其他业务。确认已检查路由并继续？",App.Label,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            }
            busy=true; Buttons();status.Text="正在配置 Windows 服务，请稍候…";
            await Task.Run(()=>Setup.Apply(c));
            if(Setup.LastBackup!=null)MessageBox.Show(this,"安装完成。原目录已完整备份到\n"+Setup.LastBackup,App.Label);
            exists=true;TryLoad(false);UpdateStatus();
        }catch(Exception e){Error(e);}finally{busy=false;Buttons();}
    }
    void Remove(object sender,EventArgs e){
        clock.Stop();
        bool removed=false;
        try{removed=Setup.ConfirmRemove();}
        catch(Exception ex){Error(ex);}
        finally{if(removed)Close();else clock.Start();}
    }
    void Logs(object sender,EventArgs e){
        try{
            using(var f=new Form{Text="运行日志   /   每份 512 KiB，保留两份，最新记录在下方",Width=825,Height=480,StartPosition=FormStartPosition.CenterParent}){
                var box=new TextBox{ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Both,WordWrap=false,Dock=DockStyle.Fill,BackColor=Color.White,Font=Font};
                box.Text=(File.Exists(App.Log+".old")?App.Read(App.Log+".old"):"")+(File.Exists(App.Log)?App.Read(App.Log):"暂无记录");
                if(File.Exists(ProxySetup.Log))box.Text+="\r\n—— 出站代理 ——\r\n"+(File.Exists(ProxySetup.Log+".old")?App.Read(ProxySetup.Log+".old"):"")+App.Read(ProxySetup.Log);
                f.Controls.Add(box);
                f.Shown+=delegate{box.SelectionStart=box.TextLength;box.ScrollToCaret();};f.ShowDialog(this);
            }
        }catch(Exception ex){Error(ex);}
    }
}
}
