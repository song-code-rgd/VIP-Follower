using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Vip {
// Settings remain in the protected install root. Each install owns a different
// subdirectory so even a late delete of the legacy name cannot hit a new image.
static class ServiceImage {
    const string FileName="VipFollower.exe";
    internal static string NewPath(string home){
        return Path.Combine(home,"app-"+Guid.NewGuid().ToString("N"),FileName);
    }
    internal static string Command(string exe,bool proxy){
        return "\""+exe+"\" "+(proxy?"--proxy":"--service");
    }
    internal static string Resolve(string home,string command){
        var legacy=Path.Combine(home,FileName);
        if(string.Equals(command,Command(legacy,false),StringComparison.OrdinalIgnoreCase))return legacy;
        string prefix="\""+Path.Combine(home,"app-");
        if(command==null || !command.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) ||
            command.Length<prefix.Length+32)return null;
        Guid id;
        if(!Guid.TryParseExact(command.Substring(prefix.Length,32),"N",out id))return null;
        var exe=Path.Combine(home,"app-"+id.ToString("N"),FileName);
        return string.Equals(command,Command(exe,false),StringComparison.OrdinalIgnoreCase)?exe:null;
    }
    internal static string Root(string exe){
        string parent=Path.GetDirectoryName(exe);
        return string.Equals(Path.GetFileName(parent),App.Name,StringComparison.OrdinalIgnoreCase)?
            parent:Directory.GetParent(parent).FullName;
    }
    internal static void RequireProtectedRoot(string home){
        if((File.GetAttributes(home)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("安装目录不能是链接。");
        var security=Directory.GetAccessControl(home);
        var admin=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        if(!security.AreAccessRulesProtected || !admin.Equals(security.GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException("安装目录的所有者或权限已更改，已取消升级。");
        foreach(FileSystemAccessRule rule in security.GetAccessRules(true,true,typeof(SecurityIdentifier))){
            if(rule.AccessControlType==AccessControlType.Allow && !admin.Equals(rule.IdentityReference) && !system.Equals(rule.IdentityReference))
                throw new UnauthorizedAccessException("安装目录存在额外的访问授权，已取消升级。");
        }
    }
    internal static bool IsPreviousRelease(string file){
        if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)return false;
        using(var stream=File.OpenRead(file))
        using(var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant()==
                "3ba46a02dfbba75559553efac4d2c32f3a74af8015468346e8f2062166bb3515";
    }
    internal static void Stage(byte[] source,string exe,Action<string> createPrivate){
        string dir=Path.GetDirectoryName(exe);
        if(Directory.Exists(dir))throw new IOException("程序目录已存在，未覆盖。");
        createPrivate(dir);
        try{
            using(var src=new MemoryStream(source,false))
            using(var sha=SHA256.Create()){
                var expected=sha.ComputeHash(src);
                src.Position=0;
                using(var dst=new FileStream(exe,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    src.CopyTo(dst);dst.Flush(true);
                }
                using(var check=File.OpenRead(exe)){
                    if(!expected.SequenceEqual(sha.ComputeHash(check)))throw new IOException("新程序校验失败。");
                }
            }
        }catch{
            File.Delete(exe);
            Directory.Delete(dir,false);
            throw;
        }
    }
    internal static void Switch(string old,string next,bool proxy,Action<string,bool> set,Action publish){
        bool coreAttempted=false,proxyAttempted=false;
        try{
            coreAttempted=true;set(next,false);
            if(proxy){proxyAttempted=true;set(next,true);}
            publish();
        }catch(Exception original){
            Exception rollback=null;
            if(proxyAttempted)try{set(old,true);}catch(Exception ex){rollback=ex;}
            if(coreAttempted)try{set(old,false);}catch(Exception ex){rollback=ex;}
            if(rollback!=null)throw new IOException("切换失败且未完全回滚。已保留两份程序，请检查服务路径。"+rollback.Message);
            throw new IOException("切换失败，已恢复原服务路径。"+original.Message);
        }
    }
}
}
