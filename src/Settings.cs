using System;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

internal sealed class Settings
{
    const string Key=@"Software\NativeWifiHotspot";
    const string Run=@"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Item="ChengKongWifiHub";
    public string Ssid="WiFiHub", Password=Generate();
    public bool Login,Auto,HideQr,Tray=true;
    public int Theme;
    public UplinkMode Uplink=UplinkMode.Regular;
    internal static UplinkMode LoadUplink(object saved){
        // Older builds stored 2 for the former TUN-only option.
        return saved is int mode && (mode==(int)UplinkMode.Auto || mode==2)
            ? UplinkMode.Auto : UplinkMode.Regular;
    }
    public static void SaveUplink(UplinkMode mode){
        using(var key=Registry.CurrentUser.CreateSubKey(Key))key.SetValue("Uplink",(int)mode);
    }
    // Negative values are preset durations. Non-negative values are local minutes after midnight.
    public int ShutdownChoice=23*60+30;
    public static void SaveShutdownChoice(int choice){
        using(var key=Registry.CurrentUser.CreateSubKey(Key))key.SetValue("ShutdownChoice",choice);
    }
    public static string Generate(){
        const string valid="23456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        var bytes=new byte[16];
        using(var rng=RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        return new string(bytes.Select(b=>valid[b%valid.Length]).ToArray());
    }
    public void Validate(){
        if(string.IsNullOrWhiteSpace(Ssid)||Ssid.Any(char.IsControl)||Encoding.UTF8.GetByteCount(Ssid)>32)
            throw new ArgumentException("热点名称应占 1–32 个 UTF-8 字节，不能包含控制字符。");
        if(Password.Length<8||Password.Length>63||Password.Any(c=>c<32||c>126))
            throw new ArgumentException("密码需要 8–63 个可打印 ASCII 字符。");
    }
    public void Load(){
        using(var run=Registry.CurrentUser.OpenSubKey(Run))
            Login=run!=null && run.GetValue(Item)!=null;
        using(var k=Registry.CurrentUser.OpenSubKey(Key)){
            if(k==null)return;
            Uplink=LoadUplink(k.GetValue("Uplink"));
            if(k.GetValue("ShutdownChoice") is int choice && ShutdownPlan.Valid(choice))ShutdownChoice=choice;
            string ssid=(string)k.GetValue("SSID");
            byte[] data=(byte[])k.GetValue("Secret");
            if(data==null || ssid==null) return;
            Password=Encoding.UTF8.GetString(ProtectedData.Unprotect(data,null,DataProtectionScope.CurrentUser));
            Ssid=ssid;
            Theme=Math.Max(0,Math.Min(2,(int)k.GetValue("Theme",0)));
            Auto=(int)k.GetValue("Auto",0)==1;
            Tray=(int)k.GetValue("Tray",1)==1;
            HideQr=(int)k.GetValue("HideQr",0)==1;
            Validate();
        }
    }
    public void Save(bool startup){
        Validate();
        var encrypted=ProtectedData.Protect(Encoding.UTF8.GetBytes(Password),null,DataProtectionScope.CurrentUser);
        using(var k=Registry.CurrentUser.CreateSubKey(Key)){
            k.SetValue("SSID",Ssid); k.SetValue("Secret",encrypted);
            k.SetValue("HideQr",HideQr?1:0);
            k.SetValue("Theme",Theme); k.SetValue("Tray",Tray?1:0); k.SetValue("Auto",Auto?1:0);
        }
        if(startup)using(var run=Registry.CurrentUser.CreateSubKey(Run)){
            if(Login)run.SetValue(Item,"\""+Assembly.GetExecutingAssembly().Location+"\" --login");
            else run.DeleteValue(Item,false);
        }
    }
}
