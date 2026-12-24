using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32;

namespace Vip {
static class InstallFiles {
    // RegistryKey can omit empty REG_MULTI_SZ fields. Examine every non-empty
    // path, including rename destinations, instead of assuming source/dest pairs.
    internal static IEnumerable<string> Pending(){
        using(var key=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager")){
            if(key==null)throw new IOException("无法核对系统待重启操作，已停止安装。");
            foreach(var name in new[]{"PendingFileRenameOperations","PendingFileRenameOperations2"}){
                object value=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                if(value==null)continue;
                var paths=value as string[];
                if(paths==null)throw new IOException("无法识别系统待重启操作，已停止安装。");
                foreach(var path in paths)yield return path;
            }
        }
    }

    internal static bool Conflicts(string home,IEnumerable<string> pending){
        string exe=Path.Combine(home,App.Name+".exe");
        foreach(string raw in pending){
            if(string.IsNullOrEmpty(raw))continue;
            string path=raw.TrimStart('!').Replace('/','\\').TrimEnd('\\');
            if(path.StartsWith("*1",StringComparison.Ordinal))path=path.Substring(2).TrimStart('!');
            foreach(string prefix in new[]{@"\??\",@"\\?\",@"\DosDevices\"}){
                if(path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)){
                    path=path.Substring(prefix.Length);break;
                }
            }
            if(string.Equals(path,home,StringComparison.OrdinalIgnoreCase) ||
               string.Equals(path,exe,StringComparison.OrdinalIgnoreCase))return true;
        }
        return false;
    }

    internal static string Prepare(string home,IEnumerable<string> pending,Action<string> createPrivate){
        if(Conflicts(home,pending))
            throw new IOException("Windows 仍有针对安装目录或主程序的重启操作。请先重启电脑，再运行安装程序。请勿手动清空安装目录或修改系统待处理记录。");
        string saved=null;
        if(Directory.Exists(home)){
            if((File.GetAttributes(home)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("安装目录是链接，已保留原目录并取消安装。");
            saved=home+".backup-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N");
            LeaveDirectory(home);
            try{Directory.Move(home,saved);}
            catch(IOException ex){throw new IOException("原目录仍被占用，已保留。请关闭占用程序并从解压目录重试，无需删除旧文件。"+ex.Message);}
        }
        try{createPrivate(home);}
        catch{Restore(home,saved);throw;}
        return saved;
    }

    internal static void Restore(string home,string saved){
        if(saved==null)return;
        if(Directory.Exists(home) || File.Exists(home))
            throw new IOException("安装未完成。目标路径仍被占用，已保留原目录备份。\n"+saved);
        Directory.Move(saved,home);
    }

    internal static void LeaveDirectory(string home){
        string current=Environment.CurrentDirectory.TrimEnd('\\')+"\\";
        if(current.StartsWith(home.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))
            Environment.CurrentDirectory=Environment.SystemDirectory;
    }

    // A delayed delete is tied to a path. Never give Windows a path that
    // a subsequent installation might reuse, even during install rollback.
    internal static bool RemoveExecutable(string exe,Action<string> createPrivate,Action<string> defer,string installRoot=null){
        string home=Path.GetDirectoryName(exe);
        LeaveDirectory(installRoot??home);
        bool immediate=true;
        try{File.Delete(exe);}
        catch(Exception e){
            if(!(e is IOException || e is UnauthorizedAccessException))throw;
            string retired=(installRoot??home)+".removed-"+Guid.NewGuid().ToString("N");
            string old=Path.Combine(retired,"old.bin");
            createPrivate(retired);
            try{File.Move(exe,old);}
            catch(Exception moveError){
                Directory.Delete(retired,false);
                throw new IOException("原程序被占用，未安排删除安装路径。请关闭占用程序后核对残留文件。\n"+exe,moveError);
            }
            defer(old);
            defer(retired);
            immediate=false;
        }
        if(Directory.GetFileSystemEntries(home).Length==0)Directory.Delete(home,false);
        return immediate;
    }
}
}
