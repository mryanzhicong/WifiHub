using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Forms=System.Windows.Forms;

internal sealed class ShutdownPlan
{
    public readonly DateTime DueUtc;
    public bool CanArm(DateTime nowUtc){return DueUtc>=nowUtc.AddSeconds(60);}
    public static bool Valid(int choice){
        return choice==-30 || choice==-60 || choice==-120 || choice==-180 || (choice>=0 && choice<1440);
    }
    public ShutdownPlan(int choice,DateTime nowUtc){
        if(!Valid(choice))throw new ArgumentOutOfRangeException(nameof(choice));
        if(choice<0){DueUtc=nowUtc.AddMinutes(-choice);return;}
        var local=nowUtc.ToLocalTime();
        var target=local.Date.AddMinutes(choice);
        if(target<=local)target=target.AddDays(1);
        DueUtc=target.ToUniversalTime();
    }
}

internal sealed partial class Dashboard
{
    ShutdownPlan plan;
    Forms.ToolStripItem cancelTimer;
    Window shutdownAlert;
    TextBlock countdown;
    bool stoppingForShutdown;
    DateTime lastCheck;

    DateTime PickerTime(){
        return (plan??new ShutdownPlan(settings.ShutdownChoice,DateTime.UtcNow)).DueUtc.ToLocalTime();
    }

    void ScheduleShutdown(int minutes,int hour,int minute){
        if(minutes<0 || hour<0 || hour>23 || minute<0 || minute>59)
            throw new ArgumentOutOfRangeException();
        int choice=minutes>0?-minutes:hour*60+minute;
        if(!ShutdownPlan.Valid(choice))throw new ArgumentOutOfRangeException();
        if(!ArmShutdown(choice))return;
        try{Settings.SaveShutdownChoice(choice);}
        catch(Exception){ShowToast("定时已启用，但未能保存时间偏好");}
    }

    void RepeatShutdown(){
        ArmShutdown(settings.ShutdownChoice);
    }

    bool ArmShutdown(int choice){
        if(closing||closed)return false;
        var now=DateTime.UtcNow;
        var next=new ShutdownPlan(choice,now);
        if(!next.CanArm(now)){
            UpdateShutdown();
            ShowToast(plan==null?"请至少提前 1 分钟设置关机":"不足 1 分钟，已保留原关机时间");
            return false;
        }
        ClearShutdown();
        settings.ShutdownChoice=choice;
        lastCheck=now;
        plan=next;
        UpdateShutdown();
        Log("已安排一次关机 "+PickerTime().ToString("MM-dd HH:mm:ss"));
        return true;
    }

    void ClearShutdown(){
        plan=null;
        stoppingForShutdown=false;
        var alert=shutdownAlert;
        shutdownAlert=null;
        countdown=null;
        if(alert!=null)alert.Close();
    }

    void CancelShutdown(){
        ClearShutdown();
        UpdateShutdown();
        Log("已取消定时关机");
        ShowToast("已取消定时关机");
    }

    void UpdateShutdown(){
        var choice=settings.ShutdownChoice;
        string time=plan==null && choice<0?(choice==-30?"30 分钟后":(-choice/60)+" 小时后"):PickerTime().ToString("HH:mm");
        string remaining="";
        if(plan!=null){
            int seconds=Math.Max(0,(int)Math.Ceiling((plan.DueUtc-lastCheck).TotalSeconds));
            remaining=seconds==0?"正在准备关机…":string.Format("剩余 {0:00}:{1:00}:{2:00}",seconds/3600,seconds/60%60,seconds%60);
            if(countdown!=null)countdown.Text=seconds==0?"正在准备关机…":seconds+" 秒后关闭电脑";
        }
        RenderTimerPicker(plan!=null,time,remaining);
        if(cancelTimer!=null)cancelTimer.Visible=plan!=null;
    }

    void WarnShutdown(){
        countdown=new TextBlock{FontSize=19,FontWeight=FontWeights.SemiBold};
        var panel=new StackPanel{Margin=new Thickness(22)};
        panel.Children.Add(countdown);
        panel.Children.Add(new TextBlock{Text="请保存正在编辑的文件。",Margin=new Thickness(0,8,0,18)});
        var cancel=new Button{Content="取消关机",Padding=new Thickness(14,6,14,6),HorizontalAlignment=HorizontalAlignment.Right};
        panel.Children.Add(cancel);
        var alert=new Window{Title="澄空热点 · 定时关机",Content=panel,Topmost=true,
            WindowStartupLocation=WindowStartupLocation.CenterScreen,ResizeMode=ResizeMode.NoResize,
            Width=315,SizeToContent=SizeToContent.Height,FontFamily=w.FontFamily,
            Background=(Brush)w.FindResource("CardBg"),Foreground=w.Foreground};
        cancel.Click+=(s,e)=>CancelShutdown();
        alert.PreviewKeyDown+=(s,e)=>{if(e.Key==Key.Escape)CancelShutdown();};
        alert.Closed+=(s,e)=>{
            if(shutdownAlert==alert){shutdownAlert=null;CancelShutdown();}
        };
        shutdownAlert=alert;
        UpdateShutdown();
        alert.Show();
    }

    void CheckShutdown(DateTime now,Action request){
        try{
            // Never catch up a missed deadline after suspend or a stalled UI.
            double left=(plan.DueUtc-now).TotalSeconds;
            if((left<=60 && (now-lastCheck).TotalSeconds>5) || left < -60 || now<lastCheck.AddSeconds(-2)){
                CancelShutdown();
                Hint("时间跳变或错过提醒，已取消关机",15);
                return;
            }
            lastCheck=now;
            UpdateShutdown();
            if(left>60)return;
            if(shutdownAlert==null){
                if(left<=0){CancelShutdown();return;}
                WarnShutdown();
            }
            if(left>0 || busy)return;
            retry=DateTime.MaxValue;
            if(running||needsStop){
                if(stoppingForShutdown){CancelShutdown();return;}
                stoppingForShutdown=true;
                Control("stop");
                return;
            }
            ClearShutdown();
            UpdateShutdown();
            metrics.Flush();
            Log("正在请求 Windows 关机");
            request();
        }catch(Exception){
            CancelShutdown();
            throw;
        }
    }

    static void RequestShutdown(){
        var info=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"shutdown.exe"),"/s /t 0"){
            UseShellExecute=false,CreateNoWindow=true
        };
        using(var process=Process.Start(info)){
            if(process==null || (process.WaitForExit(1500) && process.ExitCode!=0))
                throw new InvalidOperationException("Windows 未接受关机请求");
        }
    }
}
