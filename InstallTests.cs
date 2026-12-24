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
        }finally{
            foreach(var file in root.GetFiles("*",SearchOption.AllDirectories))file.Delete();
            foreach(var dir in root.GetDirectories())dir.Delete(false);
            root.Delete(false);
        }
    }
}
}
