using System;
using System.Windows;

internal static class SelfTest
{
    [STAThread]
    public static int Main(string[] args){
        try{
            if(Program.LaunchArgs(false,"S-1")!="--elevated S-1" ||
               Program.LaunchArgs(true,"S-1")!="--elevated S-1 --login")
                throw new Exception("Login argument forwarding");
            var settings=new Settings();
            settings.Validate();
            settings.Ssid=new string('中',11);
            try{settings.Validate();throw new Exception("SSID length check");}catch(ArgumentException){}
            Metrics.SelfTest();
            UplinkTests.Run();
            WifiQr.SelfTest();
            new Application();
            Dashboard.Verify();
            return 0;
        }catch(Exception e){
            Console.Error.WriteLine(e);
            return 1;
        }
    }
}
