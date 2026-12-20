using System;
using System.Windows;
using System.Windows.Controls;

internal sealed partial class Dashboard
{
    internal static void Verify(){
        new Dashboard(new Settings{Theme=1},new Metrics(null),null).VerifyWindow();
    }

    void VerifyWindow(){
        if(B("RepairSharing").Visibility!=Visibility.Collapsed)throw new Exception("Repair hidden by default");
        running=true;
        repairId=Guid.NewGuid();
        Render();
        if(B("RepairSharing").Visibility!=Visibility.Visible || !B("RepairSharing").IsEnabled)
            throw new Exception("Orphan repair action");
        LayoutContent(804,460);
        if(C<TextBlock>("Hint").ActualWidth<150)throw new Exception("Repair status clipped");
        running=false;
        repairId=Guid.Empty;
        Render();
        VerifyStatusIcons();
        if(w.FindName("FollowTun")!=null)throw new Exception("Obsolete uplink control");
        VerifyShutdown();
        foreach(string view in new[]{"log","home"}){
            SwitchView(view);
            LayoutContent(864,518);
        }
        if(C<Image>("QrPreview").Source==null)throw new Exception("Initial QR preview");
        settings.HideQr=true;UpdateQrPreview();
        if(C<Image>("QrPreview").Source!=null || !Credentials().HideQr)throw new Exception("QR privacy");
        settings.HideQr=false;UpdateQrPreview();
        if(C<Image>("QrPreview").Source==null)throw new Exception("QR restore");
        if(B("Save").Visibility!=Visibility.Collapsed)throw new Exception("Save button hidden when clean");
        if(C<Grid>("NoteBar").Visibility!=Visibility.Collapsed)throw new Exception("NoteBar hidden when no selection");

        string saved=settings.Ssid;
        Box("Ssid").Text="NewHotspot";
        if(B("Save").Visibility!=Visibility.Visible)throw new Exception("Save button shown when dirty");
        Reveal();Box("Plain").Text="Draft4321";
        SwitchView("log");
        if(C<Border>("LogView").Visibility!=Visibility.Visible || Box("Plain").Visibility!=Visibility.Collapsed)
            throw new Exception("Log switch");
        SwitchView("home");
        if(C<Grid>("HomeView").Visibility!=Visibility.Visible || Secret()!="Draft4321")
            throw new Exception("Return home");
        if(!Dirty||Credentials().Ssid!="NewHotspot")throw new Exception("SSID editing");
        Box("Ssid").Text=saved;
        Reveal();Box("Plain").Text="Test4321";Reveal();
        if(Credentials().Password!="Test4321")throw new Exception("Password editing");

        C<PasswordBox>("Secret").Password="short";
        if(C<TextBlock>("QrErrorText").Visibility!=Visibility.Visible)throw new Exception("Invalid QR fallback");

        C<PasswordBox>("Secret").Password=settings.Password;
        if(C<StackPanel>("QrPreviewPanel").Visibility!=Visibility.Visible)throw new Exception("QR recovery");

        settings.Theme=2;ApplyTheme();Render();
        if(Secret()!=settings.Password || B("Restart").IsEnabled || !B("StartBtn").IsEnabled || B("StopBtn").IsEnabled)
            throw new Exception("Stopped UI state");

        activeName="Test";activeSecret=settings.Password;running=true;Render();
        if(!B("Restart").IsEnabled || B("StartBtn").IsEnabled || !B("StopBtn").IsEnabled)
            throw new Exception("Running UI state");

        busy=true;Render();
        if(B("StartBtn").IsEnabled || B("StopBtn").IsEnabled || B("Restart").IsEnabled)
            throw new Exception("Transition lock");

        busy=running=false;Render();
        metrics.Devices.Add(new Peer{Name="测试手机",IP="192.168.137.2",Mac="02-00-00-00-00-02",State="近期可达",Duration="00:05:12"});
        Render();Peers.Items.Refresh();Peers.SelectedIndex=0;
        if(C<Grid>("NoteBar").Visibility!=Visibility.Visible || !B("SaveNote").IsEnabled || C<StackPanel>("EmptyPeers").Visibility==Visibility.Visible)
            throw new Exception("Peer display");
        Box("Note").Text="Mate 40";
        B("SaveNote").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Render();
        if(Peers.SelectedItem!=null || C<Grid>("NoteBar").Visibility!=Visibility.Collapsed || metrics.Devices[0].Name!="Mate 40")
            throw new Exception("Save and close note");
        Peers.SelectedIndex=0;
        if(Box("Note").Text!="Mate 40")throw new Exception("Reopen saved note");
        Box("Note").Text="草稿";
        B("CancelNote").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if(Peers.SelectedItem!=null || C<Grid>("NoteBar").Visibility!=Visibility.Collapsed || metrics.Devices[0].Note!="Mate 40")
            throw new Exception("Cancel note");

        metrics.Devices.Add(new Peer{Name="手机",IP="192.168.137.3",Mac="02-00-00-00-00-03",State="已发现",Duration="00:04:11"});
        metrics.Devices.Add(new Peer{Name="平板",IP="192.168.137.4",Mac="02-00-00-00-00-04",State="已发现",Duration="00:02:06"});
        Peers.Items.Refresh();
        Peers.SelectedIndex=0;
        VerifyLayout(864,518,3);
        VerifyLayout(804,460,2);

        Log("自测日志写入成功");
        ShowToast("自测提示");
        if(C<Border>("Toast").Visibility!=Visibility.Visible)throw new Exception("Toast display");
        ShowToast("");
        w.UpdateLayout();
    }

    void VerifyShutdown(){
        var midnight=new DateTime(2026,12,15,0,0,0,DateTimeKind.Local);
        var start=midnight.AddMinutes(-15).ToUniversalTime();
        var nextMidnight=new ShutdownPlan(0,start);
        if(nextMidnight.CanArm(start.AddMinutes(14).AddSeconds(1)) || !nextMidnight.CanArm(start.AddMinutes(14)))
            throw new Exception("Minimum shutdown notice");
        Box("ShutdownHour").Text="23";
        Box("ShutdownMinute").Text="59";
        if(B("HourUp").IsEnabled || B("MinuteUp").IsEnabled)throw new Exception("Upper time limit");
        Box("ShutdownHour").Text="00";
        Box("ShutdownMinute").Text="00";
        if(B("HourDown").IsEnabled || B("MinuteDown").IsEnabled)throw new Exception("Lower time limit");
        Box("ShutdownMinute").Text="60";
        if(B("ApplyShutdown").IsEnabled)throw new Exception("Invalid minute");
        if(new ShutdownPlan(0,start).DueUtc!=midnight.ToUniversalTime() ||
           new ShutdownPlan(60,midnight.AddHours(1).ToUniversalTime()).DueUtc!=midnight.AddDays(1).AddHours(1).ToUniversalTime())
            throw new Exception("Next local shutdown time");
        foreach(int minutes in new[]{30,60,120,180})
            if(new ShutdownPlan(-minutes,start).DueUtc!=start.AddMinutes(minutes))throw new Exception("Timer duration");
        if(ShutdownPlan.Valid(-1)||ShutdownPlan.Valid(1440)||Check("ShutdownEnabled").IsChecked==true)
            throw new Exception("Inactive shutdown defaults");
        settings.ShutdownChoice=-60;
        lastCheck=midnight.ToUniversalTime();
        plan=new ShutdownPlan(0,lastCheck);
        UpdateShutdown();
        if(C<TextBlock>("ShutdownRemaining").Text!="剩余 24:00:00")throw new Exception("Full day countdown");
        RepeatShutdown();
        if(Check("ShutdownEnabled").IsChecked!=true || Credentials().ShutdownChoice!=-60)throw new Exception("Enable shutdown");
        int requests=0;
        Action simulate=()=>requests++;
        CheckShutdown(plan.DueUtc.AddSeconds(1),simulate);
        if(plan!=null || requests!=0)throw new Exception("Missed shutdown after sleep");
        RepeatShutdown();
        lastCheck=plan.DueUtc.AddSeconds(-1);
        shutdownAlert=new Window();
        busy=true;
        CheckShutdown(plan.DueUtc,simulate);
        if(plan==null || requests!=0)throw new Exception("Wait for hotspot operation");
        busy=false;
        CheckShutdown(plan.DueUtc.AddSeconds(1),simulate);
        if(plan!=null || requests!=1 || Check("ShutdownEnabled").IsChecked==true)throw new Exception("One-shot shutdown");
        RepeatShutdown();
        CancelShutdown();
        if(plan!=null || Check("ShutdownEnabled").IsChecked==true)throw new Exception("Cancel shutdown");
        ShowToast("");
    }

    void VerifyStatusIcons(){
        var appIcon=w.Icon as System.Windows.Media.Imaging.BitmapFrame;
        if(appIcon==null || appIcon.PixelWidth!=256 || appIcon.PixelHeight!=256 ||
            C<Image>("BrandIcon").Source!=appIcon)throw new Exception("Application icon");
        var pixels=new byte[4];
        var bgra=new System.Windows.Media.Imaging.FormatConvertedBitmap(appIcon,System.Windows.Media.PixelFormats.Bgra32,null,0);
        bgra.CopyPixels(new Int32Rect(128,32,1,1),pixels,4,0);
        if(pixels[3]<240 || pixels[0]<pixels[2]+100)throw new Exception("Blue application icon");
        using(var icon=LoadTrayIcon())
        using(tray=new System.Windows.Forms.NotifyIcon{Icon=icon})
        using(trayToggle=new System.Windows.Forms.ToolStripMenuItem())
        using(trayRestart=new System.Windows.Forms.ToolStripMenuItem()){
            if(icon.Width!=32 || icon.Height!=32)throw new Exception("Tray icon size");
            // Check the actual HICON. Framework Icon.ToBitmap misreads PNG-compressed ICO frames.
            using(var handleIcon=System.Drawing.Icon.FromHandle(tray.Icon.Handle))
            using(var bitmap=handleIcon.ToBitmap()){
                var frame=System.Linq.Enumerable.Single(appIcon.Decoder.Frames,f=>f.PixelWidth==32);
                var reference=new System.Windows.Media.Imaging.FormatConvertedBitmap(frame,System.Windows.Media.PixelFormats.Bgra32,null,0);
                var data=new byte[32*32*4];
                reference.CopyPixels(data,32*4,0);
                for(int y=0;y<32;y++)for(int x=0;x<32;x++){
                    var pixel=bitmap.GetPixel(x,y);
                    int i=(y*32+x)*4;
                    if(pixel.A!=data[i+3] || (pixel.A==255 &&
                        (pixel.B!=data[i] || pixel.G!=data[i+1] || pixel.R!=data[i+2])))
                        throw new Exception("Tray and application icons differ");
                }
            }
            foreach(bool active in new[]{false,true,false}){
                running=active;
                Render();
                if(tray.Icon!=icon || w.Icon!=appIcon || tray.Text.Contains("已停止")==active)
                    throw new Exception("Tray icon and status tooltip");
            }
        }
        tray=null;trayToggle=trayRestart=null;
    }

    void LayoutContent(int width,int height){
        var root=(FrameworkElement)w.Content;
        root.Measure(new Size(width,height));
        root.Arrange(new Rect(0,0,width,height));
        root.UpdateLayout();
        Draw();
        root.UpdateLayout();
    }

    void VerifyLayout(int width,int height,int rows){
        LayoutContent(width,height);
        var last=Peers.ItemContainerGenerator.ContainerFromIndex(rows-1) as FrameworkElement;
        if(last==null || last.ActualHeight<=0 ||
           last.TranslatePoint(new Point(0,last.ActualHeight),Peers).Y>Peers.ActualHeight+1)
            throw new Exception("Device row clipped at "+width);
        var plot=C<Grid>("Plot");
        var bubble=C<Border>("Bubble");
        if(plot.ActualWidth<1)throw new Exception("Plot is empty");
        for(int i=0;i<sampleTimes.Length;i++){
            sampleTimes[i]=DateTime.Today.AddSeconds(i);
            down[i]=i*1000;
            up[i]=i*50;
        }
        foreach(int i in new[]{0,32,59}){
            InspectSample(plot.ActualWidth*i/59.0);
            plot.UpdateLayout();
            var left=Canvas.GetLeft(bubble);
            if(left<0 || left+bubble.ActualWidth>plot.ActualWidth+1)
                throw new Exception("Hover overflow");
            if(C<TextBlock>("SampleTime").Text!=sampleTimes[i].ToString("HH:mm:ss") ||
               C<TextBlock>("SampleDown").Text!="下载  "+Size(down[i])+"/s" ||
               C<TextBlock>("SampleUp").Text!="上传  "+Size(up[i])+"/s")
                throw new Exception("Incorrect hover sample");
        }
    }
}
