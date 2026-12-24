using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Collections.Generic;
using System.Globalization;
namespace LocalCheck {
sealed class Bucket {
    public long Good,Bad,Renew,Changed,Gap,Pongs,Fail,Drop,Reopen;
    public double Max,Sum;
    public void Add(Bucket other){
        Good+=other.Good;Bad+=other.Bad;Renew+=other.Renew;Changed+=other.Changed;Gap+=other.Gap;
        Pongs+=other.Pongs;Fail+=other.Fail;Drop+=other.Drop;Reopen+=other.Reopen;
        Sum+=other.Sum;Max=Math.Max(Max,other.Max);
    }
    public string Mean {get{return Pongs==0?"—":(Sum/Pongs).ToString("0.000");}}
    public bool Issues {get{return Bad+Changed+Gap+Fail+Drop+Reopen>0;}}
}
sealed class Audit {
    readonly object sync=new object();
    readonly Bucket[] hours=Enumerable.Range(0,24).Select(i=>new Bucket()).ToArray();
    readonly Queue<string> issues=new Queue<string>();
    readonly DateTime start=DateTime.Now;
    readonly Stopwatch watch=Stopwatch.StartNew();
    readonly Func<double> simulated;
    readonly Meter meter=new Meter();
    public readonly int Count,Interval;
    public readonly IPAddress Address;
    public readonly bool Loop;
    int active,peak;uint? valid;
    double? frozen;
    double lastSample;
    public void Freeze(){lock(sync){frozen=Elapsed;if(Elapsed-lastSample>5){Current.Gap++;Event("结束前采样空档超过 5 秒");}}}
    public double Elapsed {get{lock(sync)return frozen??(simulated==null?watch.Elapsed.TotalSeconds:simulated());}}
    public Audit(IPAddress ip,int count,int delay,Func<double> fakeClock=null){
        if(count<1||count>32||delay<100||delay>10000)throw new ArgumentOutOfRangeException();
        Address=ip;Count=count;Interval=delay;Loop=IPAddress.IsLoopback(ip);simulated=fakeClock;
    }
    static string Time(double t){var ts=TimeSpan.FromSeconds(t);return ((int)ts.TotalHours).ToString("00")+":"+ts.Minutes.ToString("00")+":"+ts.Seconds.ToString("00");}
    static int Hour(double t){return Math.Min(23,(int)(t/3600));}
    Bucket Current {get{return hours[Hour(Elapsed)];}}
    Bucket Total(){
        var a=new Bucket();foreach(var b in hours)a.Add(b);return a;
    }
    public Bucket Snapshot(){lock(sync)return Total();}
    void Event(string msg){
        if(issues.Count>=60)issues.Dequeue();
        issues.Enqueue(Time(Elapsed)+"   "+(msg.Length>160?msg.Substring(0,160):msg));
    }
    public void Connected(bool again){lock(sync){active++;peak=Math.Max(active,peak);if(again)Current.Reopen++;}}
    public void Closed(){lock(sync)active--;}
    public void RoundTrip(double ms){lock(sync){var b=Current;b.Pongs++;b.Sum+=ms;b.Max=Math.Max(b.Max,ms);}}
    public void Failure(bool connected,string msg){
        lock(sync){
            if(connected)Current.Drop++;else Current.Fail++;
            Event((connected?"TCP 断开  ":"TCP 建连失败  ")+msg);
        }
    }
    public void Observe(Info? row,bool ok,string error){
        lock(sync){
            var b=Current;int gaps=meter.Gaps,renew=meter.Renew,changed=meter.Replaced;
            if(Loop)row=new Info{Seconds=0,Stamp=1};
            valid=row.HasValue?(uint?)row.Value.Seconds:null;
            lastSample=Elapsed;meter.Record(lastSample,row,ok);
            if(meter.Gaps!=gaps){b.Gap++;Event("采样空档超过 5 秒");}
            if(meter.Replaced!=changed){b.Changed++;Event("地址创建时间发生变化");}
            if(meter.Renew!=renew)b.Renew++;
            if(ok && row.HasValue)b.Good++;
            else{b.Bad++;Event("地址或 HTTP 检查失败  "+error);}
        }
    }
    // A full hour should contain more than isolated successful echoes. Allow
    // for scheduling and round-trip time without treating sparse data as a pass.
    bool Sparse(Bucket b){return b.Pongs*Interval*2L<3600000L*Count;}
    string Verdict(Bucket a,double t,bool final){
        if(a.Issues)return "检测到异常，请查看分时统计和事件";
        if(a.Pongs==0 || peak<Count || a.Good==0)return "样本不足";
        if(!Loop && a.Renew==0)return "未观察到续期，暂无法判断";
        if(!final)return "采样中，暂未发现异常";
        if(t<86400)return "提前停止，仅有部分时段数据";
        if(hours.Any(Sparse))return "TCP 回包覆盖不足，请复测";
        if(a.Good<40000 || hours.Any(h=>h.Good==0))return "采样覆盖不足，请复测";
        return Loop?"回环测试未发现异常，未验证虚拟 IP":"24 小时本机采样未发现异常";
    }
    public string[] Lines(bool final){
        lock(sync){
            var a=Total();double t=Elapsed;
            return new[]{
                (final?(t>=86400?"已结束":"已提前停止"):"运行中")+"   "+Time(t)+"    ·    "+Verdict(a,t,final),
                string.Format("HTTP 成功 {0:N0}    失败 {1}    空档 {2}    ",a.Good,a.Bad,a.Gap)+(Loop?"回环演练，无 IP 续期":string.Format("剩余 {0} 秒    续期 {1}    重建 {2}",valid.HasValue?valid.ToString():"—",a.Renew,a.Changed)),
                string.Format("TCP {0} / {1} 路    回包 {2:N0}    建连失败 {3}    断开 {4}    重连 {5}",active,Count,a.Pongs,a.Fail,a.Drop,a.Reopen),
                "往返耗时（毫秒）    平均 "+a.Mean+"    最大 "+a.Max.ToString("0.000"),
                issues.Count==0?"未记录异常":issues.Last()
            };
        }
    }
    static string E(string s){return WebUtility.HtmlEncode(s);}
    public string Html(bool final){
        lock(sync){
            double t=Elapsed;var a=Total();var sb=new StringBuilder();
            string state=simulated!=null?"模拟时钟 · 测试数据":!final?"进度快照 · 未完成":t<86400?"提前停止 · 不足 24 小时":"已运行满 24 小时";
            string type=Loop?"本机回环演练 · 未验证虚拟 IP":"本机虚拟 IP 测试";
            sb.Append(@"<!doctype html><html lang='zh-CN'><meta charset='utf-8'><meta name='viewport' content='width=device-width, initial-scale=1'><title>VIP Follower | 稳定性报告</title>
<style>body{background:#edf3f5;color:#193545;font:15px/1.6 'Microsoft YaHei',sans-serif;margin:0}main{max-width:1100px;margin:auto;padding:30px 4%;background:white}header{border-bottom:2px solid #128078;padding-bottom:18px}h1{font-size:27px;margin:6px 0}small,footer{color:#486275}strong{color:#006b61}section{display:flex;flex-wrap:wrap;gap:16px;margin:22px 0}section div{flex:1;min-width:140px;background:#f0f6f5;padding:12px}b{font-size:20px;display:block}table{font-size:13px;border-collapse:collapse;width:100%;white-space:nowrap}th,td{padding:6px;text-align:right;border-bottom:1px solid #dce6e9}th{background:#e1ecef}td:first-child,th:first-child{text-align:left}tr.bad{background:#fff0e1;color:#863309}h2{font-size:17px;margin:24px 0 8px}article{overflow-x:auto}p{margin:5px 0}li{font:13px/1.6 monospace}footer{border-top:1px solid #cdd;padding-top:12px;margin-top:25px;font-size:13px}@media print{main{padding:0}body{background:#fff}tr{break-inside:avoid}article{overflow:visible}}</style><main><header><small>VIP FOLLOWER　/　1.3.4　 ·　");
            sb.Append(type+"　 ·　"+state+"</small><h1>"+Address+"　稳定性报告</h1><strong>"+Verdict(a,t,final)+"</strong>");
            sb.Append("<p>开始 "+start.ToString("yyyy-MM-dd HH:mm:ss")+"　 ·　生成 "+DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"　 ·　经过 "+Time(t)+"</p>");
            sb.Append("<p>本机 TCP "+Count+" 路，每路往返后等待 "+Interval+" ms，每次 256 字节，逐字节校验。HTTP 约每 2 秒一次。</p></header>");
            sb.Append("<section><div>HTTP 成功 / 失败<b>"+a.Good+" / "+a.Bad+"</b></div><div>TCP 成功回包<b>"+a.Pongs.ToString("N0")+"</b></div><div>断开 / 重连<b>"+a.Drop+" / "+a.Reopen+"</b></div><div>往返均值 / 峰值（ms）<b>"+a.Mean+" / "+a.Max.ToString("0.000")+"</b></div></section>");
            sb.Append("<p>峰值并发 "+peak+" / "+Count+"　建连失败 "+a.Fail+"　采样空档 "+a.Gap+(Loop?"　回环模式不测租期。":"　观察到续期 "+a.Renew+"　地址重建 "+a.Changed)+"</p>");
            sb.Append("<h2>每小时统计</h2><article><table><thead><tr><th>经过时段</th><th>HTTP 成功</th><th>失败</th><th>续期</th><th>重建</th><th>空档</th><th>TCP 回包</th><th>建连失败</th><th>断开</th><th>重连</th><th>平均 ms</th><th>最大 ms</th></tr></thead><tbody>");
            for(int i=0;i<=Hour(t);i++){
                var b=hours[i];
                bool sparse=t>=(i+1)*3600 && Sparse(b);
                sb.Append("<tr"+(b.Issues||sparse?" class='bad'":"")+"><td>"+i+" – "+(i+1)+" h"+(sparse?" · TCP 样本不足":"")+"</td>");
                foreach(object n in new object[]{b.Good,b.Bad,Loop?"—":b.Renew.ToString(),Loop?"—":b.Changed.ToString(),b.Gap,b.Pongs,b.Fail,b.Drop,b.Reopen,b.Mean,b.Max.ToString("0.000")})sb.Append("<td>"+n+"</td>");
                sb.Append("</tr>");
            }
            sb.Append("</tbody></table></article><h2>最近异常（最多 60 条）</h2>");
            if(issues.Count==0)sb.Append("<p>无异常记录。</p>");else{sb.Append("<ul>");foreach(var e in issues)sb.Append("<li>"+E(e)+"</li>");sb.Append("</ul>");}
            sb.Append("<footer>本机收发，无法验证异机访问、交换机、业务接口或双机接管。HTTP 失败含地址不可用，空档包括首次、相邻检查及结束前超过 5 秒的等待。每个完整小时的 TCP 回包数低于按并发数和间隔估算的 50% 时，标为样本不足。续期按有效期读数回升估算，可能漏计。断开后自动重连。每小时按测试开始时间划分，最后一行可能不足一小时。时间为本机时间。</footer></main></html>");
            return sb.ToString();
        }
    }
}
sealed class ReportFile {
    public readonly string FileName;
    public static string Folder {get{return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"VipFollower","Reports");}}
    public ReportFile(string folder){
        Directory.CreateDirectory(folder);
        FileName=Path.Combine(folder,"VIP-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8)+".html");
    }
    public void Save(string html){
        string stage=FileName+".tmp";
        try{
            File.WriteAllText(stage,html,new UTF8Encoding(false));
            if(File.Exists(FileName))File.Replace(stage,FileName,null);else File.Move(stage,FileName);
        }finally{if(File.Exists(stage))File.Delete(stage);}
        var files=new DirectoryInfo(Path.GetDirectoryName(FileName)).GetFiles("VIP-*.html").Where(f=>System.Text.RegularExpressions.Regex.IsMatch(f.Name,@"^VIP-\d{8}-\d{6}-[a-f0-9]{8}\.html$") && f.FullName!=FileName).OrderByDescending(f=>f.LastWriteTimeUtc);
        foreach(var file in files.Skip(6))file.Delete();
    }
}
}
