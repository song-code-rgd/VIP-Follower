using System;
using System.Drawing;
using System.Windows.Forms;
using System.IO;
using System.Threading.Tasks;

namespace Vip {
class DetailForm:Form {
    protected readonly Color ink=Color.FromArgb(23,43,66),teal=Color.FromArgb(0,110,104);
    protected Label Line(string text,int y,int height,bool emphasis=false){
        var l=new Label{Text=text,UseMnemonic=false,ForeColor=emphasis?teal:ink,Font=new Font(Font,emphasis?FontStyle.Bold:FontStyle.Regular)};
        l.SetBounds(24,y,620,height);Controls.Add(l);return l;
    }
    protected DetailForm(string title,int height){
        Text="VIP Follower   /   "+title;ClientSize=new Size(664,height);StartPosition=FormStartPosition.CenterParent;
        BackColor=Color.White;Font=new Font("Microsoft YaHei UI",10);FormBorderStyle=FormBorderStyle.FixedDialog;
        MinimizeBox=MaximizeBox=false;
    }
}
sealed class RelayDialog:DetailForm {
    internal readonly CheckBox EnabledRule=new CheckBox();
    internal readonly TextBox Editor=new TextBox();
    readonly Button save;
    bool busy;
    internal RelayDialog(string initial):base("出站代理",470){
        EnabledRule.Text="使用虚拟 IP 主动连接客户接口";EnabledRule.ForeColor=teal;
        EnabledRule.Font=new Font(Font,FontStyle.Bold);EnabledRule.SetBounds(24,16,580,32);Controls.Add(EnabledRule);
        Line("默认关闭。只转发本机发往 127.0.0.1 指定端口的 TCP 连接，其他接口保持直连。\n请先确认 WMS 可以修改接口地址。备机和预览模式均拒绝转发。",58,55);
        Line("每行一条规则     本机端口     客户 IPv4 地址     客户端口",121,26,true);
        Line("例如   18080   10.30.8.200   8080       本机端口 1024–65535，最多 16 条。",150,28);
        Editor.Multiline=true;Editor.ScrollBars=ScrollBars.Vertical;Editor.WordWrap=false;
        Editor.Font=new Font("Consolas",12);Editor.SetBounds(26,182,610,124);Controls.Add(Editor);
        int split=initial.IndexOf('\n');
        Editor.Text=split<0?"":initial.Substring(split+1).Replace("\r","").Replace("\n",Environment.NewLine);
        EnabledRule.Checked=initial.StartsWith("on\n",StringComparison.Ordinal);
        Editor.Enabled=EnabledRule.Checked;
        EnabledRule.CheckedChanged+=delegate{Editor.Enabled=EnabledRule.Checked;};
        Line("示例对应的 WMS 地址为 http://127.0.0.1:18080/原路径。关闭前请恢复原地址。\n代理不改写 Host 或证书。使用 HTTPS 前请核对域名、SNI 和证书。",325,62);
        var cancel=new Button{Text="取消",DialogResult=DialogResult.Cancel,FlatStyle=FlatStyle.Flat,ForeColor=ink};
        cancel.SetBounds(362,405,110,40);Controls.Add(cancel);CancelButton=cancel;
        save=new Button{Text="保存代理设置",BackColor=teal,ForeColor=Color.White,FlatStyle=FlatStyle.Flat};
        save.SetBounds(486,405,150,40);Controls.Add(save);save.Click+=Save;
        FormClosing+=delegate(object sender,FormClosingEventArgs a){if(busy)a.Cancel=true;};
    }
    async void Save(object sender,EventArgs args){
        if(busy)return;
        try{
            string data=(EnabledRule.Checked?"on\n":"off\n")+Editor.Text.Trim().Replace("\r","");
            var rules=Rules.Parse(data);
            string message=rules.Length==0?"关闭代理并停止监听？请确保已恢复 WMS 原地址。":
                "启用 "+rules.Length+" 条规则并设置代理开机自启？\n本机其他程序也可使用这些端口。目标不可用或 VIP 未就绪时不会改走物理 IP。";
            if(MessageBox.Show(this,message+"\n保存会断开现有代理连接，不会重启跟随服务。",App.Label,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            busy=true;Enabled=false;
            await Task.Run(()=>ProxySetup.Apply(data));
            busy=false;DialogResult=DialogResult.OK;
        }catch(Exception ex){MessageBox.Show(this,ex.Message,App.Label,MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{busy=false;Enabled=true;}
    }
}
sealed class HealthDialog:DetailForm {
    readonly Label core,proxy;
    readonly Timer timer=new Timer();
    internal HealthDialog():base("运行健康",395){
        Line("地址跟随服务",20,28,true);core=Line("",56,124);
        Line("出站代理",190,28,true);proxy=Line("",225,110);
        Line("每 2 秒刷新。统计随服务重启或地址切换重新开始，备份仅保留最近 5 份。",348,35);
        timer.Interval=2000;timer.Tick+=delegate{RefreshData();};RefreshData();timer.Start();
    }
    void RefreshData(){
        try{
            var main=Channel.Read(Channel.Core);var extra=Channel.Read(Channel.Proxy);
            core.Text=main==null?"未收到实时状态，请核对服务和运行日志。":main[0]+"\r\n"+main[1];
            proxy.Text=extra==null?(ProxySetup.Read().StartsWith("on\n",StringComparison.Ordinal)?
                "已配置，未收到代理状态。请检查服务、端口占用和代理日志。":"已关闭"):extra[0]+"\r\n"+extra[1];
        }catch(Exception e){proxy.Text=e.Message;}
    }
    protected override void Dispose(bool disposing){if(disposing)timer.Dispose();base.Dispose(disposing);}
}
}
