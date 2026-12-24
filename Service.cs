using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Reflection;

[assembly:AssemblyTitle("VIP Follower")]
[assembly:AssemblyProduct("VIP Follower")]
[assembly:AssemblyVersion("1.3.4.0")]
[assembly:AssemblyDescription("IPv4 虚拟地址跟随服务")]
namespace Vip {
static class App {
    public const string Name="VipFollower", Label="VIP Follower";
    static string SelectImage(){
        string d=@"D:\";
        var programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        using(var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+Name)){
            string command=key==null?null:key.GetValue("ImagePath") as string;
            foreach(string root in new[]{d,programFiles}){
                var image=ServiceImage.Resolve(Path.Combine(root,Name),command);
                if(image!=null)return image;
            }
            if(key!=null)throw new IOException("同名服务位于其他位置，已拒绝操作。");
        }
        bool useD=Directory.Exists(d) && new DriveInfo(d).DriveType==DriveType.Fixed && new DriveInfo(d).DriveFormat=="NTFS";
        return ServiceImage.NewPath(Path.Combine(useD?d:programFiles,Name));
    }
    public static readonly string Exe=SelectImage(),Home=ServiceImage.Root(Exe);
    public static readonly string Config=Path.Combine(Home,"settings.dat"),
        Status=Path.Combine(Home,"status.txt"), Log=Path.Combine(Home,"history.log");
    public static void Write(string path,string content){
        string tmp=path+".new";
        File.WriteAllText(tmp,content,new UTF8Encoding(false));
        if(File.Exists(path))File.Replace(tmp,path,null); else File.Move(tmp,path);
    }
    public static string Read(string path){
        using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
        using(var r=new StreamReader(f))return r.ReadToEnd();
    }
    public static void Record(string msg){AppendLog(Log,msg);}
    internal static void AppendLog(string path,string msg){
        try{
            if(msg.Length>2048)msg=msg.Substring(0,2048)+"…";
            var data=Encoding.UTF8.GetBytes(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"  "+msg+Environment.NewLine);
            if(File.Exists(path) && new FileInfo(path).Length+data.Length>524288){
                File.Delete(path+".old");File.Move(path,path+".old");
            }
            using(var f=new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read))f.Write(data,0,data.Length);
        }catch{}
    }
    [STAThread] static void Main(string[] args){
        if(args.Length==1 && args[0]=="--proxy"){
            if(!Environment.UserInteractive)ServiceBase.Run(new ProxyService());
            return;
        }
        if(args.Length==1 && args[0]=="--service"){
            if(!Environment.UserInteractive) ServiceBase.Run(new Follower());
            return;
        }
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        try{
            using(Mutex gate=new Mutex(false,@"Global\VipFollower_Control_v1")){
                bool acquired;
                try{acquired=gate.WaitOne(0);}catch(AbandonedMutexException){acquired=true;}
                if(!acquired){ MessageBox.Show("管理窗口已在运行，请先关闭它。",Label); return; }
                try{
                    if(args.Length==1 && args[0]=="--remove")Setup.ConfirmRemove();
                    else Setup.OpenManager();
                }finally{gate.ReleaseMutex();}
            }
        }catch(Exception e){MessageBox.Show(e.Message,Label,MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
}
sealed class Follower:ServiceBase {
    readonly ManualResetEvent done=new ManualResetEvent(false);
    Thread thread;
    string last;
    public Follower(){ServiceName=App.Name; CanShutdown=true; AutoLog=false;}
    protected override void OnStart(string[] args){
        done.Reset(); last=null; thread=new Thread(Loop); thread.IsBackground=true; thread.Start();
    }
    internal static bool TryPublish(Action write){
        try{write();return true;}
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
        catch(System.Security.SecurityException){return false;}
    }
    bool statusWarning;
    void Info(string s){
        bool ok=TryPublish(()=>Publish(s));
        if(!ok && !statusWarning)App.Record("状态文件暂时无法写入，保持地址跟随并重试更新。");
        if(ok && statusWarning)App.Record("状态文件已恢复写入。");
        statusWarning=!ok;
    }
    void Publish(string s){
        if(last!=s){App.Record(s);last=s;}
        else if(File.Exists(App.Status) && (DateTime.UtcNow-File.GetLastWriteTimeUtc(App.Status)).TotalSeconds<300)return;
        App.Write(App.Status,DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"  "+s);
    }
    void Loop(){
        Switcher engine=null; Stopwatch watch=Stopwatch.StartNew();
        var host=new WinHost();var routes=new NativeRoutes();
        var history=new History(App.Config);
        using(var health=new Health(Channel.Core)){
        try{
            while(!done.WaitOne(0)){
                try{
                    string warning="";
                    if(engine==null){
                        engine=new Switcher(history.Load(),c=>new Engine(c,host,routes),host.Read,c=>history.Save(new Plan(c)),App.Record);
                        if(history.Message!="")App.Record(history.Message);
                    }
                    else if(!engine.Pending){
                        try{engine.Begin(Plan.Read());}
                        catch(Exception ex){warning="配置读取失败，保持当前设置 · "+ex.Message+" · ";}
                    }
                    string state=engine.Tick(watch.ElapsedMilliseconds,()=>done.WaitOne(0));
                    var active=engine.ActiveEngine;
                    if(!engine.Pending && (!active.C.Live || active.Ready)){
                        try{history.Confirm(active.C);}catch(Exception){warning+="备份写入失败 · ";}
                    }
                    string display=(engine.Config.Live?"运行  ":"预览  ")+warning+state;
                    health.Publish(display,"本次地址维护    续期成功 "+active.Renewals+"    维护失败 "+active.FailedRenewals+
                        "    恢复 "+active.Recovered+"    地址异常丢失 "+active.Losses+"\r\n最近续期    "+
                        (active.LastRenewal.HasValue?active.LastRenewal.Value.ToString("yyyy-MM-dd HH:mm:ss"):"暂无"),active.Proof);
                    try{Info(display);}catch(Exception logError){App.Record("状态输出失败："+logError.Message);}
                }catch(Exception ex){
                    string err=ex.Message;
                    health.Publish("保护暂停 · "+err,"","");
                    if(engine!=null)try{engine.Release();}catch(Exception re){err+=" / 释放失败："+re.Message;}
                    try{ Info("保护暂停 · "+err); }catch{}
                }
                if(done.WaitOne(1000))break;
            }
        }finally{
            health.Publish("服务已停止","","");
            try{if(engine!=null)engine.Release(); Info("服务已停止");}
            catch(Exception e){App.Record("停止时释放失败，请检查限时地址："+e.Message);}
        }
        }
    }
    protected override void OnStop(){
        done.Set();
        if(thread!=null && !thread.Join(18000))App.Record("停止超时，等待地址租期结束");
    }
    protected override void OnShutdown(){OnStop();}
}
static class Setup {
    const string ServiceKey=@"SYSTEM\CurrentControlSet\Services\"+App.Name;
    const string Uninstall=@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\"+App.Name;
    static string Command {get{return "\""+App.Exe+"\" --service";}}
    public static bool Installed(){
        using(var k=Registry.LocalMachine.OpenSubKey(ServiceKey)){
            if(k==null)return false;
            if(!string.Equals(k.GetValue("ImagePath") as string,Command,StringComparison.OrdinalIgnoreCase))
                throw new Exception("同名服务位于其他位置，已拒绝操作。请从原安装位置管理服务。");
            return true;
        }
    }
    internal static bool CanManage(string installedVersion){
        return installedVersion==typeof(App).Assembly.GetName().Version.ToString();
    }
    internal static string AutomaticCommand(string name){return "config "+name+" start= auto";}
    internal static bool IsDelayed(int start,int delayed){return start==2 && delayed!=0;}
    static bool Delayed(string name){
        using(var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+name)){
            return key!=null && IsDelayed((int)key.GetValue("Start",-1),(int)key.GetValue("DelayedAutoStart",0));
        }
    }
    internal static string StartupLabel(){
        using(var key=Registry.LocalMachine.OpenSubKey(ServiceKey)){
            if(key==null)return "默认开机自动启动";
            int start=(int)key.GetValue("Start",-1);
            if(IsDelayed(start,(int)key.GetValue("DelayedAutoStart",0)))return "自动（延迟启动）";
            return start==2?"开机自动启动":start==3?"手动启动":start==4?"已禁用":"启动类型未知";
        }
    }
    internal static string ChangeImageCommand(string path,bool proxy){
        return "config "+(proxy?ProxySetup.Name:App.Name)+" binPath= \"\\\""+path+"\\\" "+(proxy?"--proxy":"--service")+"\"";
    }
    static void ChangeImage(string path,bool proxy){
        Sc(ChangeImageCommand(path,proxy));
        using(var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+(proxy?ProxySetup.Name:App.Name))){
            if(key==null || !string.Equals(key.GetValue("ImagePath") as string,ServiceImage.Command(path,proxy),StringComparison.OrdinalIgnoreCase))
                throw new IOException("Windows 服务路径回读不一致。");
        }
    }
    static void PublishImage(RegistryKey key,string path,string version){
        key.SetValue("DisplayIcon",path);
        key.SetValue("UninstallString","\""+path+"\" --remove");
        key.SetValue("DisplayVersion",version);
    }
    // v1.3.2 and v1.3.3 use the same settings and proxy format. Only future service
    // launches change. The running process and its leases are left untouched.
    static bool OfferUpgrade(){
        string previous=string.Equals(App.Exe,Path.Combine(App.Home,App.Name+".exe"),StringComparison.OrdinalIgnoreCase)?"1.3.2":"1.3.3";
        using(var key=Registry.LocalMachine.OpenSubKey(Uninstall,true)){
            if(key==null || !object.Equals(key.GetValue("DisplayVersion"),previous) ||
               !string.Equals(key.GetValue("InstallLocation") as string,App.Home,StringComparison.OrdinalIgnoreCase))return false;
            if(MessageBox.Show("检测到 "+previous+"。是否保留配置并升级到 1.3.4？\n\n将校验新文件并切换服务启动路径。当前服务不会重启，停止的服务不会自动启动。下次启动使用新版。",
                App.Label,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return true;
            ServiceImage.RequireProtectedRoot(App.Home);
            if(!Installed())throw new IOException("服务状态已变化，请重新打开程序。");
            if(File.Exists(App.Exe) && FileVersionInfo.GetVersionInfo(App.Exe).FileVersion!=previous+".0")
                throw new IOException("旧程序与安装版本不一致，已取消升级。");
            if(InstallFiles.Conflicts(App.Home,InstallFiles.Pending()))
                throw new IOException("仍有待重启文件操作，请先重启后再运行新版升级，无需卸载旧版。");
            bool proxy=ProxySetup.Installed();
            History.Checked(App.Config);
            string next=ServiceImage.NewPath(App.Home);
            ServiceImage.Stage(File.ReadAllBytes(Application.ExecutablePath),next,Folder);
            ServiceImage.Switch(App.Exe,next,proxy,ChangeImage,delegate{
                try{PublishImage(key,next,"1.3.4");}
                catch{PublishImage(key,App.Exe,previous);throw;}
            });
            MessageBox.Show("启动路径已更新。下次启动服务时使用新版。\n请重新打开本安装包中的管理程序，或运行以下文件。\n"+next,App.Label);
            return true;
        }
    }
    // Never start a disabled/manual service or restart a live VIP to change its startup type.
    internal static void OpenManager(){
        bool installed=Installed();
        if(installed){
            if(OfferUpgrade())return;
            string version=FileVersionInfo.GetVersionInfo(App.Exe).FileVersion;
            bool compatible=CanManage(version);
            var names=new System.Collections.Generic.List<string>();
            if(Delayed(App.Name))names.Add(App.Name);
            if(Delayed(ProxySetup.Name) && ProxySetup.Installed() && ProxySetup.Read().StartsWith("on\n",StringComparison.Ordinal))
                names.Add(ProxySetup.Name);
            if(names.Count>0){
                string message="已安装 "+version+"，以下服务设置了延迟启动。\n"+string.Join("、",names)+
                    "\n\n是否改为开机自动启动？下次开机生效，无需登录。不会重启服务、替换程序或修改 IP 配置。";
                if(MessageBox.Show(message,App.Label,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes){
                    foreach(var name in names){
                        if(!(name==App.Name?Installed():ProxySetup.Installed()) || !Delayed(name))continue;
                        Sc(AutomaticCommand(name));
                        if(Delayed(name))throw new Exception("请在 services.msc 核对 "+name+" 的启动类型。");
                    }
                }
            }
            if(!compatible){
                MessageBox.Show("当前安装版本 "+version+"  ·  "+StartupLabel()+"\n请从以下路径管理现有配置。\n"+App.Exe+
                    "\n\n完整升级请先记录配置，在维护时段卸载旧版后安装新版。",App.Label);
                return;
            }
        }
        Application.Run(new PanelForm(installed));
    }
    public static ServiceControllerStatus State(){
        using(var sc=new ServiceController(App.Name))return sc.Status;
    }
    public static bool Running(){return State()==ServiceControllerStatus.Running;}
    internal static void Manage(ServiceAction action){
        if(!Installed())throw new Exception("请先安装服务。");
        Operations.Run(action,State(),Stop,Start);
        App.Record("管理操作完成 · "+action);
    }
    internal static string CreateCommand(string exe){
        return "create "+App.Name+" binPath= \"\\\""+exe+"\\\" --service\" start= auto DisplayName= \"VIP Follower - IPv4\"";
    }
    internal static void Sc(string args){
        var si=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"sc.exe"),args){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Environment.SystemDirectory
        };
        using(var p=Process.Start(si)){
            if(!p.WaitForExit(20000))throw new Exception("服务管理操作超时，请检查 services.msc");
            if(p.ExitCode!=0)throw new Win32Exception(p.ExitCode);
        }
    }
    static void Stop(){
        using(var sc=new ServiceController(App.Name)){
            if(sc.Status==ServiceControllerStatus.StartPending)sc.WaitForStatus(ServiceControllerStatus.Running,TimeSpan.FromSeconds(15));
            if(sc.Status!=ServiceControllerStatus.Stopped && sc.Status!=ServiceControllerStatus.StopPending)sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped,TimeSpan.FromSeconds(30));
        }
    }
    static void Start(){
        using(var sc=new ServiceController(App.Name)){
            try{File.Delete(App.Status);}catch(IOException){}catch(UnauthorizedAccessException){}
            sc.Start();sc.WaitForStatus(ServiceControllerStatus.Running,TimeSpan.FromSeconds(20));
        }
    }
    static void Folder(string path){
        if(Directory.Exists(path)||File.Exists(path))throw new Exception("安装目录已存在，未覆盖任何文件。请确认是否有旧安装残留或待重启清理。");
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        var admins=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        acl.SetOwner(admins);
        foreach(var sid in new[]{admins,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)})
            acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        byte[] raw=acl.GetSecurityDescriptorBinaryForm();
        GCHandle h=GCHandle.Alloc(raw,GCHandleType.Pinned);
        try{
            var sa=new Security {Size=Marshal.SizeOf(typeof(Security)),Descriptor=h.AddrOfPinnedObject()};
            if(!CreateDirectory(path,ref sa))throw new Win32Exception(Marshal.GetLastWin32Error());
        }finally{h.Free();}
    }
    [StructLayout(LayoutKind.Sequential)] struct Security {public int Size; public IntPtr Descriptor; public int Inherit;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool CreateDirectory(string name,ref Security sa);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool MoveFileEx(string file,string dest,int flags);
    internal static string LastBackup {get;private set;}
    public static void Apply(Settings c){
        LastBackup=null;
        var history=new History(App.Config);
        var saved=new Plan(c);
        if(Installed()){
            if(!CanManage(FileVersionInfo.GetVersionInfo(App.Exe).FileVersion))
                throw new Exception("已安装的是其他版本。请记下配置，并在维护时段卸载旧服务后再安装当前版本。");
            var status=State();
            if(status!=ServiceControllerStatus.Running && status!=ServiceControllerStatus.Stopped)
                throw new Exception("服务正在转换状态，请稍后再保存。");
            bool running=status==ServiceControllerStatus.Running;
            string backup=App.Read(App.Config);
            var plan=Plan.Read();
            if(plan.Next!=null && c.Live)throw new Exception("上次换址尚未完成。请等待结果，或取消实际挂载并保存预览以终止换址。");
            if(Plan.ChangesAddress(plan.Current,c)){
                var net=new WinHost();
                var request=new Plan(plan.Current,c,net.Read(plan.Current).Active || net.Read(c).Active);
                history.Save(request);
                if(!running){
                    try{Start();}
                    catch{
                        Stop();history.Save(Plan.Parse(backup));throw;
                    }
                }
                return;
            }
            Stop();
            backup=App.Read(App.Config);
            try{history.Save(saved); Start();}
            catch{
                Stop(); history.Save(Plan.Parse(backup)); if(running)Start(); throw;
            }
            return;
        }
        if(Registry.LocalMachine.OpenSubKey(Uninstall)!=null)throw new Exception("发现同名卸载记录，已取消安装。");
        if(ProxySetup.Installed())throw new IOException("代理服务仍在使用此目录，已取消安装。");
        byte[] installer=File.ReadAllBytes(Application.ExecutablePath);
        string savedFolder=InstallFiles.Prepare(App.Home,InstallFiles.Pending(),Folder);
        bool created=false;
        try{
            ServiceImage.Stage(installer,App.Exe,Folder);
            history.Save(saved);
            Sc(CreateCommand(App.Exe));
            created=true;
            if(!Installed())throw new Exception("未找到新安装的服务。");
            Sc("failure "+App.Name+" reset= 86400 actions= restart/5000/restart/15000/restart/30000");
            using(var k=Registry.LocalMachine.CreateSubKey(Uninstall)){
                k.SetValue("DisplayName",App.Label);
                PublishImage(k,App.Exe,"1.3.4");
                k.SetValue("InstallLocation",App.Home);
                k.SetValue("NoModify",1); k.SetValue("NoRepair",1);
            }
            Start();
            LastBackup=savedFolder;
            if(savedFolder!=null)App.Record("旧目录已备份至 "+savedFolder);
        }catch{
            if(created){Stop(); Sc("delete "+App.Name);}
            Registry.LocalMachine.DeleteSubKey(Uninstall,false);
            Clean();
            InstallFiles.Restore(App.Home,savedFolder);
            throw;
        }
    }
    static bool Clean(){
        InstallFiles.LeaveDirectory(App.Home);
        foreach(string path in new[]{App.Config,App.Config+".new",App.Log,App.Log+".old",App.Status,App.Status+".new"})
            File.Delete(path);
        foreach(string file in History.Files(App.Config).Concat(new[]{ProxySetup.FileName,ProxySetup.Log,ProxySetup.Log+".old"})){
            File.Delete(file);File.Delete(file+".new");
        }
        bool clean=true;
        if(Directory.Exists(Path.GetDirectoryName(App.Exe)))
            clean=InstallFiles.RemoveExecutable(App.Exe,Folder,DeferRemoval,App.Home);
        string legacy=Path.Combine(App.Home,App.Name+".exe");
        if(File.Exists(legacy) && ServiceImage.IsPreviousRelease(legacy))
            clean=InstallFiles.RemoveExecutable(legacy,Folder,DeferRemoval)&&clean;
        if(Directory.Exists(App.Home) && Directory.GetFileSystemEntries(App.Home).Length==0)Directory.Delete(App.Home,false);
        return clean;
    }
    static void DeferRemoval(string path){
        const int DelayUntilReboot=4;
        if(!MoveFileEx(path,null,DelayUntilReboot))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"旧文件已隔离，无法安排重启清理。请在程序退出后核对 "+path);
    }
    // Once SCM has accepted deletion, close the manager even if file cleanup fails.
    internal static string FinishRemoval(Func<bool> cleanup){
        const string done="服务已卸载。请核对虚拟 IP 已释放。";
        try{
            return done+(cleanup()?"":"\n已隔离正在使用的旧程序，重启时仅清理隔离副本。");
        }catch(Exception ex){
            return done+"\n部分清理未完成。请关闭占用目录的窗口，从解压目录运行新版，无需手动删除文件夹。\n"+ex.Message;
        }
    }
    public static bool ConfirmRemove(){
        if(!Installed())throw new Exception("此服务器尚未安装本服务。");
        if(MessageBox.Show("停止并卸载本机 VIP Follower？\n将释放本服务持有的虚拟 IP，移除配置和日志。使用该 IP 的连接会中断。",App.Label,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return false;
        ProxySetup.Remove();
        Stop(); Sc("delete "+App.Name);
        string message=FinishRemoval(delegate{
            Registry.LocalMachine.DeleteSubKey(Uninstall,false);
            return Clean();
        });
        MessageBox.Show(message,App.Label);
        return true;
    }
}
}
