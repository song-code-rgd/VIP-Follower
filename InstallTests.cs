using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Vip {
static class InstallTests {
    internal static int HoldImage(){
        Console.WriteLine("ready");
        Console.ReadLine();
        return 0;
    }

    static void MakeFolder(string path){Directory.CreateDirectory(path);}

    internal static void Run(Action<bool,string> ok,Action<Action,string> fail){
        var root=Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory,"install-"+Guid.NewGuid().ToString("N")));
        string home=Path.Combine(root.FullName,"VipFollower");
        string exe=Path.Combine(home,"VipFollower.exe");
        var queue=new List<string>();
        try{
            foreach(string entry in new[]{@"\??\"+exe.ToUpperInvariant(),@"\\?\"+home+@"\",
                "!"+exe,home,@"\DosDevices\"+exe}){
                fail(()=>InstallFiles.Prepare(home,new[]{"unrelated",entry,""},MakeFolder),"legacy pending path blocks reuse");
                ok(!Directory.Exists(home),"blocked before writing installation");
            }
            ok(InstallFiles.Conflicts(@"C:\Program Files\VipFollower",new[]{@"\??\C:\Program Files\VipFollower\VIPFOLLOWER.EXE"}),
                "protected path in Program Files");
            ok(!InstallFiles.Conflicts(home,new[]{exe+".backup",home+"2",Path.Combine(root.FullName,"VipFollower.exe"),""}),
                "no false positives on similar paths");
            // Read-only access, no reboot operations submitted to the real registry.
            InstallFiles.Pending().ToArray();
            InstallFiles.Prepare(home,new string[0],MakeFolder);
            File.WriteAllText(exe,"locked");
            using(File.Open(exe,FileMode.Open,FileAccess.Read,FileShare.Read)){
                fail(()=>InstallFiles.RemoveExecutable(exe,MakeFolder,queue.Add),"exclusive lock blocks rename");
                ok(queue.Count==0 && File.Exists(exe),"never enqueue fixed paths on failed rename");
            }
            var unrelated=Path.Combine(home,"keep.txt");
            File.WriteAllText(unrelated,"untouched");
            ok(InstallFiles.RemoveExecutable(exe,MakeFolder,queue.Add) && queue.Count==0 &&
               File.ReadAllText(unrelated)=="untouched","normal uninstall preserves other files");
            File.Delete(unrelated);
            Directory.Delete(home);
            for(int pass=0;pass<2;pass++){
                InstallFiles.Prepare(home,queue,MakeFolder);
                File.Copy(Assembly.GetExecutingAssembly().Location,exe);
                var info=new ProcessStartInfo(exe,"--hold-image"){
                    UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,
                    CreateNoWindow=true,WorkingDirectory=root.FullName
                };
                using(var child=Process.Start(info)){
                    try{
                        var ready=child.StandardOutput.ReadLineAsync();
                        if(!ready.Wait(8000) || ready.Result!="ready")throw new Exception("image lock helper failed");
                        int before=queue.Count;
                        bool removed=InstallFiles.RemoveExecutable(exe,MakeFolder,queue.Add);
                        ok(!File.Exists(exe) && !Directory.Exists(home),"running image leaves install path available");
                        ok(!removed && queue.Count==before+2,"in-use executable queued in private folder");
                    }finally{
                        child.StandardInput.Close();
                        if(!child.WaitForExit(8000))throw new Exception("image lock helper did not exit");
                    }
                }
                ok(!InstallFiles.Conflicts(home,queue) && queue.All(p=>p.StartsWith(root.FullName+Path.DirectorySeparatorChar)
                    && !p.StartsWith(home+Path.DirectorySeparatorChar) && p!=home),"only isolated paths queued");
            }
            ok(queue.Distinct(StringComparer.OrdinalIgnoreCase).Count()==4,"repeated uninstall uses unique paths");
            InstallFiles.Prepare(home,queue,MakeFolder);
            File.WriteAllText(exe,"new build");
            string config=Path.Combine(home,"settings.dat");
            File.WriteAllText(config,"saved config");
            foreach(var entry in queue){
                if(File.Exists(entry))File.Delete(entry);
                else Directory.Delete(entry,false);
            }
            ok(File.ReadAllText(exe)=="new build" && File.ReadAllText(config)=="saved config",
               "reboot cleanup preserves reinstalled binary and settings");
            // A deletion not visible to the preflight check can still hit the old fixed path.
            string serviceImage=ServiceImage.NewPath(home);
            byte[] source=File.ReadAllBytes(Assembly.GetExecutingAssembly().Location);
            ServiceImage.Stage(source,serviceImage,MakeFolder);
            string current=ServiceImage.Command(exe,false),proxy=ServiceImage.Command(exe,true);
            string old=current,oldProxy=proxy;
            fail(()=>ServiceImage.Switch(exe,serviceImage,true,(p,isProxy)=>{
                if(isProxy)proxy=ServiceImage.Command(p,true);else current=ServiceImage.Command(p,false);
            },()=>{throw new IOException("registry write failed");}),"upgrade errors are reported");
            ok(current==old && proxy==oldProxy,"rollback both service paths on incomplete upgrade");
            ServiceImage.Switch(exe,serviceImage,true,(p,isProxy)=>{
                if(isProxy)proxy=ServiceImage.Command(p,true);else current=ServiceImage.Command(p,false);
            },()=>{});
            ok(ServiceImage.Resolve(home,current)==serviceImage && proxy=="\""+serviceImage+"\" --proxy","upgrade switches both services");
            ok(ServiceImage.Resolve(home,old)==exe && serviceImage!=ServiceImage.NewPath(home),"legacy detection and per-install path");
            foreach(string path in new[]{Path.Combine(home,"other","VipFollower.exe"),Path.Combine(home,"app-"+new string('a',32),"..","VipFollower.exe"),
                Path.Combine(root.FullName,"VipFollower.exe"),serviceImage+".old"})
                ok(ServiceImage.Resolve(home,ServiceImage.Command(path,false))==null,"untrusted service path rejected");
            ok(ServiceImage.Resolve(home,proxy)==null && ServiceImage.Resolve(home,current+" --remove")==null,
               "unexpected flags cannot select an install path");
            fail(()=>ServiceImage.Stage(source,serviceImage,MakeFolder),"no overwrite of existing service image");
            ok(!ServiceImage.IsPreviousRelease(exe),"unknown files cannot be removed as the previous release");
            File.Delete(exe);
            ok(File.Exists(ServiceImage.Resolve(home,current)) && File.ReadAllText(config)=="saved config",
               "late boot deletion of legacy path must not remove the active service image");
            using(var child=Process.Start(new ProcessStartInfo(ServiceImage.Resolve(home,current),"--hold-image"){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,WorkingDirectory=root.FullName})){
                try{
                    var ready=child.StandardOutput.ReadLineAsync();
                    ok(ready.Wait(8000) && ready.Result=="ready","can start installed image after old path has been deleted");
                }finally{child.StandardInput.Close();child.WaitForExit(8000);}
            }
            string oldImage=current;
            fail(()=>ServiceImage.Switch(serviceImage,exe,true,(p,isProxy)=>{
                if(isProxy && p==exe)throw new IOException("proxy update refused");
                if(!isProxy)current=ServiceImage.Command(p,false);
            },()=>{}),"failed proxy change reported");
            ok(current==oldImage,"failure changing proxy restores original core path");
            bool touchedProxy=false;
            ServiceImage.Switch(exe,serviceImage,false,(p,isProxy)=>{touchedProxy|=isProxy;},()=>{});
            ok(!touchedProxy,"upgrade does not enable a missing proxy");
            ok(InstallFiles.RemoveExecutable(serviceImage,MakeFolder,queue.Add,home) &&
               !Directory.Exists(Path.GetDirectoryName(serviceImage)) && File.Exists(config),"retire only versioned executable");
            // Explorer can launch the installed manager with its own folder as the working directory.
            string cwd=Environment.CurrentDirectory;
            try{
                ServiceImage.Stage(source,serviceImage,MakeFolder);
                Environment.CurrentDirectory=Path.GetDirectoryName(serviceImage);
                InstallFiles.RemoveExecutable(serviceImage,MakeFolder,queue.Add,home);
                ok(!Directory.Exists(Path.GetDirectoryName(serviceImage)) &&
                    !Environment.CurrentDirectory.StartsWith(home,StringComparison.OrdinalIgnoreCase),
                    "uninstall releases the manager working directory");
            }finally{Environment.CurrentDirectory=cwd;}
            ok(InstallFiles.Conflicts(home,new[]{@"*1\??\"+exe}),"marked pending rename path recognized");
            string partial=Setup.FinishRemoval(()=>{throw new IOException("directory busy");});
            ok(partial.Contains("服务已卸载") && partial.Contains("directory busy"),"directory lock after service removal reports partial cleanup");
            ok(Setup.FinishRemoval(()=>false).Contains("隔离") && !Setup.FinishRemoval(()=>true).Contains("隔离"),
               "cleanup status distinguishes deferred deletion");
            var marker=Path.Combine(home,"customer-notes.txt");
            File.WriteAllText(marker,"keep");
            fail(()=>InstallFiles.Prepare(home,new string[0],p=>{throw new IOException("new folder failed");}),
                "injected creation failure");
            ok(File.ReadAllText(marker)=="keep","restore previous folder when creation fails");
            var saved=InstallFiles.Prepare(home,new string[0],MakeFolder);
            ok(Directory.GetFileSystemEntries(home).Length==0 && root.GetDirectories("VipFollower.backup-*").Length==1,
                "replace leftover install folder automatically without deleting it");
            ok(File.ReadAllText(Path.Combine(saved,"customer-notes.txt"))=="keep" &&
               File.ReadAllText(Path.Combine(saved,"settings.dat"))=="saved config","backup retains files and settings");
            fail(()=>InstallFiles.Restore(home,saved),"rollback never overwrites another installation");
            Directory.Delete(home,false);
            InstallFiles.Restore(home,saved);
            ok(File.ReadAllText(marker)=="keep" && File.ReadAllText(config)=="saved config","rollback restores original files after copy failure");
        }finally{
            foreach(var file in root.GetFiles("*",SearchOption.AllDirectories))file.Delete();
            foreach(var dir in root.GetDirectories("*",SearchOption.AllDirectories).OrderByDescending(d=>d.FullName.Length))dir.Delete(false);
            root.Delete(false);
        }
    }
}
}
