using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows;

internal static class Program
{
    static bool Admin {get{return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);}}
    const string DesktopMutex=@"Local\ChengKong.WifiHub.Desktop";
    internal static string LaunchArgs(bool login,string sid){
        return "--elevated "+sid+(login?" --login":"");
    }
    static int RequestElevation(bool login){
        // Keep the ordinary login launcher compatible with HKCU Run. It never
        // creates a window or tray icon and forwards no user-supplied arguments.
        Mutex existing;
        if(Mutex.TryOpenExisting(DesktopMutex,System.Security.AccessControl.MutexRights.Synchronize,out existing)){
            existing.Dispose();
            if(!login)MessageBox.Show("热点工具已在运行，请双击系统托盘中的 Wi-Fi 图标。","澄空热点");
            return 0;
        }
        var info=new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
            LaunchArgs(login,WindowsIdentity.GetCurrent().User.Value)){UseShellExecute=true,Verb="runas"};
        try{
            using(var child=Process.Start(info)){return child==null?1:0;}
        }catch(Win32Exception ex) when(ex.NativeErrorCode==1223){
            return 1223;
        }
    }
    [STAThread] public static int Main(string[] args){
        if(args.FirstOrDefault()=="--ics") return Admin?Engine.Worker(args):4;
        try{
            bool elevated=args.FirstOrDefault()=="--elevated";
            if(!elevated && args.Length!=0 && !(args.Length==1 && args[0]=="--login"))return 2;
            if(elevated && (!Admin || args.Length<2 || args[1]!=WindowsIdentity.GetCurrent().User.Value)){
                MessageBox.Show("请使用当前 Windows 账号授予管理员权限，以便读取本账号的热点设置。","澄空热点");
                return 2;
            }
            if(!Admin)return RequestElevation(args.Contains("--login"));
            using(var mutex=new Mutex(false,DesktopMutex))
            using(var machine=new Mutex(false,@"Global\ChengKong.WifiHub.Sharing")){
                bool owned;
                try {owned=mutex.WaitOne(0);} catch(AbandonedMutexException){owned=true;}
                if(!owned){MessageBox.Show("热点工具已在运行，请双击系统托盘中的 Wi-Fi 图标。","澄空热点");return 0;}
                bool locked=false;
                try{
                    try{if(!machine.WaitOne(0)){MessageBox.Show("其他会话正在管理热点，不能同时操作共享。","澄空热点");return 3;}}
                    catch(AbandonedMutexException){}
                    locked=true;
                    var app=new Application();
                    var settings=new Settings();
                    string loadError=null;
                    try{settings.Load();}
                    catch(Exception e){
                        settings=new Settings();
                        loadError="本机设置读取失败，请重新保存。"+e.Message;
                    }
                    var ui=new Dashboard(settings,new Metrics(),loadError);
                    app.SessionEnding+=(s,e)=>ui.EndSession();
                    ui.Run(app,args);
                } finally{if(locked)machine.ReleaseMutex();mutex.ReleaseMutex();}
            }
            return 0;
        }catch(Exception e){
            MessageBox.Show(e.GetBaseException().Message,"澄空热点");
            return 1;
        }
    }
}
