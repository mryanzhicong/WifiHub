using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

internal sealed partial class Dashboard
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    readonly Window w;
    readonly Metrics metrics;
    readonly Engine engine;
    readonly BlockingCollection<Action> commands=new BlockingCollection<Action>();
    readonly DispatcherTimer timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
    readonly DispatcherTimer toastTimer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(3.5)};
    readonly Stopwatch uptime=new Stopwatch();
    readonly double[] down=new double[60],up=new double[60];
    Settings settings;
    Forms.NotifyIcon tray;
    StatusIcon stoppedIcon, runningIcon;
    Forms.ToolStripMenuItem trayToggle,trayRestart;
    string adapter,activeName,activeSecret,source,status="开启后自动选择上网连接";
    Guid repairId;
    string repairName;
    string warning,loadError,lastQrSsid,lastQrSecret,activeView="home";
    readonly DateTime[] sampleTimes=new DateTime[60];
    int tick,notice;
    bool running,busy,closing,closed,refreshing,changingSelection,needsStop,trayHintShown,isDark;
    DateTime retry=DateTime.MaxValue;

    T C<T>(string name) where T:class {return (T)w.FindName(name);}
    Button B(string n){return C<Button>(n);}
    TextBox Box(string n){return C<TextBox>(n);}
    CheckBox Check(string n){return C<CheckBox>(n);}
    ListBox Peers {get{return C<ListBox>("Peers");}}
    void Text(string n,string value){C<TextBlock>(n).Text=value;}
    void Click(string name,Action action){ B(name).Click+=(s,e)=>Safe(action); }
    void Safe(Action action){try{action();}catch(Exception ex){Error(ex);}}

    void Error(Exception ex){
        string msg=ex.GetBaseException().Message;
        Log("[错误] "+msg);
        Hint(msg,15);
        ShowToast(msg);
        if(!w.IsVisible)Show();
    }

    void Hint(string text,int seconds=5){
        notice=seconds;
        var label=C<TextBlock>("Hint");
        label.Text=text;
        label.ToolTip=text;
    }

    void ShowToast(string message){
        if(string.IsNullOrWhiteSpace(message)){
            C<Border>("Toast").Visibility=Visibility.Collapsed;
            toastTimer.Stop();
            return;
        }
        Text("ToastText",message);
        C<Border>("Toast").Visibility=Visibility.Visible;
        toastTimer.Stop();
        toastTimer.Start();
    }

    void Log(string msg){
        if(!w.Dispatcher.CheckAccess()){w.Dispatcher.BeginInvoke(new Action(()=>Log(msg)));return;}
        var box=Box("Log");
        if(box.Text.Length>48000)box.Text=box.Text.Substring(12000);
        box.AppendText("["+DateTime.Now.ToString("HH:mm:ss")+"] "+msg+Environment.NewLine);
        if(Check("AutoScroll").IsChecked==true)box.ScrollToEnd();
    }

    void SwitchView(string view){
        if(view==activeView && view!="home")view="home";
        if(view!="home" && Box("Plain").Visibility==Visibility.Visible)Reveal();
        activeView=view;
        C<Grid>("HomeView").Visibility=view=="home"?Visibility.Visible:Visibility.Collapsed;
        C<Border>("LogView").Visibility=view=="log"?Visibility.Visible:Visibility.Collapsed;
        B("OpenLog").Content=view=="log"?"返回主页":"日志";
        if(view=="home")w.Dispatcher.BeginInvoke(new Action(Draw),DispatcherPriority.Loaded);
        if(view=="log" && Check("AutoScroll").IsChecked==true)Box("Log").ScrollToEnd();
    }

    public Dashboard(Settings initialSettings,Metrics monitor,string initialError){
        settings=initialSettings;
        metrics=monitor;
        loadError=initialError;
        using(var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))w=(Window)XamlReader.Load(s);
        using(var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("Wifi.ico")){
            var icons=new IconBitmapDecoder(s,BitmapCreateOptions.None,BitmapCacheOption.OnLoad);
            w.Icon=icons.Frames.OrderByDescending(frame=>frame.PixelWidth).First();
            C<Image>("BrandIcon").Source=w.Icon;
        }
        engine=new Engine(Log);
        engine.SetUplink(settings.Uplink);
        Check("FollowTun").IsChecked=settings.Uplink==UplinkMode.Auto;
        Check("FollowTun").Click+=(s,e)=>Safe(ChangeUplink);

        toastTimer.Tick+=(s,e)=>{toastTimer.Stop();C<Border>("Toast").Visibility=Visibility.Collapsed;};

        Box("Ssid").Text=settings.Ssid;
        C<PasswordBox>("Secret").Password=settings.Password;
        Check("Login").IsChecked=settings.Login;
        Check("Tray").IsChecked=settings.Tray;
        Check("Auto").IsChecked=settings.Auto;
        C<ComboBox>("Theme").SelectedIndex=settings.Theme;
        ApplyTheme();
        InitTimerPicker();
        UpdateShutdown();

        w.SourceInitialized+=(s,e)=>ApplyTitleBarTheme();
        w.Loaded+=(s,e)=>{ClampToWorkArea();DisableFocusVisuals(w);};
        w.PreviewKeyDown+=(s,e)=>{
            if(e.Key==Key.Escape && activeView=="home" && Peers.SelectedItem!=null){
                Peers.SelectedIndex=-1;
                e.Handled=true;
            }else if(e.Key==Key.Escape && activeView!="home" && !C<ComboBox>("Theme").IsDropDownOpen){
                SwitchView("home");
                e.Handled=true;
            }
        };

        Click("OpenLog",()=>SwitchView("log"));
        Click("CloseLog",()=>SwitchView("home"));

        // 偏好设置修改即自动保存
        C<ComboBox>("Theme").SelectionChanged+=(s,e)=>{
            Safe(()=>PersistOption(false,()=>settings.Theme=C<ComboBox>("Theme").SelectedIndex,"主题已更新"));
            ApplyTheme();
        };
        Check("Login").Click+=(s,e)=>{
            Safe(()=>PersistOption(true,()=>settings.Login=Check("Login").IsChecked==true,Check("Login").IsChecked==true?"已开启开机自启":"已关闭开机自启"));
        };
        Check("Auto").Click+=(s,e)=>{
            Safe(()=>PersistOption(false,()=>settings.Auto=Check("Auto").IsChecked==true,Check("Auto").IsChecked==true?"已开启打开程序自动开热点":"已关闭打开程序自动开热点"));
        };
        Check("Tray").Click+=(s,e)=>{
            Safe(()=>PersistOption(false,()=>settings.Tray=Check("Tray").IsChecked==true,Check("Tray").IsChecked==true?"关闭窗口时将最小化到托盘":"关闭窗口时将直接退出程序"));
        };

        Box("Ssid").TextChanged+=(s,e)=>Edited();
        Box("Plain").TextChanged+=(s,e)=>Edited();
        C<PasswordBox>("Secret").PasswordChanged+=(s,e)=>Edited();
        Box("Note").TextChanged+=(s,e)=>UpdateNotePlaceholder();

        Click("StartBtn",()=>Control("start"));
        Click("StopBtn",()=>Control("stop"));
        Click("RepairSharing",()=>{
            var id=repairId;
            if(!running||busy||closing||id==Guid.Empty)return;
            if(MessageBox.Show(w,"Windows 中的「"+repairName+"」只有单端共享记录，未配对。\n\n要撤销这条共享并按当前设置重新共享吗？如果这是其他软件的配置，请选择“否”。",
                "修复共享",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes &&
                running && !closing && !closed && id==repairId)Control("repair",false,id);
        });
        Click("Restart",()=>Control("restart"));
        Click("Exit",Quit);
        Click("Save",()=>SaveCredentials(true));
        Click("Reveal",Reveal);
        Click("Random",()=>{
            string s=Settings.Generate();
            C<PasswordBox>("Secret").Password=s;
            Box("Plain").Text=s;
            ShowToast("已生成 16 位随机密码");
        });
        Click("Copy",()=>{
            Clipboard.SetText(Secret());
            ShowToast("热点密码已复制到剪贴板");
        });
        C<Border>("QrCard").MouseLeftButtonUp+=(s,e)=>{if(!settings.HideQr)Safe(ShowQr);};
        Click("Privacy",()=>PersistOption(false,()=>{
            settings.HideQr=!settings.HideQr;
            UpdateQrPreview();
        },settings.HideQr?"已显示二维码":"已隐藏二维码"));

        Click("Reset",()=>{
            if(MessageBox.Show(w,"清零热点和所有设备的累计流量？本次流量将保留。","流量统计",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes){
                metrics.ResetTotal();
                Render();
                ShowToast("累计流量已清零");
            }
        });

        Click("CopyLogs",()=>{
            string text=Box("Log").Text;
            if(string.IsNullOrEmpty(text)){ShowToast("暂无可复制的日志");return;}
            Clipboard.SetText(text);
            ShowToast("已复制全部日志到剪贴板");
        });
        Click("ClearLogs",()=>{
            Box("Log").Clear();
            ShowToast("运行日志已清空");
        });
        Click("Export",()=>{
            var dlg=new SaveFileDialog{Filter="文本文件|*.txt",FileName="热点日志-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".txt"};
            if(dlg.ShowDialog(w)==true){
                File.WriteAllText(dlg.FileName,Box("Log").Text,Encoding.UTF8);
                ShowToast("日志已导出");
            }
        });

        Peers.SelectionChanged+=(s,e)=>{
            if(!changingSelection){
                bool selected=Peers.SelectedItem!=null;
                C<Grid>("NoteBar").Visibility=selected?Visibility.Visible:Visibility.Collapsed;
                Box("Note").Text=(Peers.SelectedItem as Peer)?.Note??"";
                B("SaveNote").IsEnabled=selected;
                UpdateNotePlaceholder();
            }
        };
        Click("CancelNote",()=>Peers.SelectedIndex=-1);
        Click("SaveNote",()=>{
            var p=Peers.SelectedItem as Peer;
            if(p==null){ShowToast("请先选择设备");return;}
            var error=metrics.SetNote(p.Mac,Box("Note").Text);
            if(error!=null){ShowToast(error);return;}
            Peers.SelectedIndex=-1;
            Peers.Items.Refresh();
            ShowToast("设备备注已保存");
        });

        var plot=C<Grid>("Plot");
        plot.SizeChanged+=(s,e)=>Draw();
        plot.MouseMove+=(s,e)=>InspectSample(e.GetPosition(plot).X);
        plot.MouseLeave+=(s,e)=>C<Canvas>("Probe").Visibility=Visibility.Collapsed;
        w.Closing+=(s,e)=>{
            if(closed)return;
            e.Cancel=true;
            if(settings.Tray)Hide(true);
            else w.Dispatcher.BeginInvoke(new Action(Quit));
        };
        w.StateChanged+=(s,e)=>{if(w.WindowState==WindowState.Minimized && settings.Tray)Hide(false);};
        timer.Tick+=(s,e)=>Safe(Tick);

        UpdateNotePlaceholder();
        Render();
        Hint(loadError??status,0);
        if(loadError!=null)Log("[警告] "+loadError);
        else Log("澄空热点已就绪。");
    }

    void ClampToWorkArea(){
        var wa=SystemParameters.WorkArea;
        double fit=Math.Min(1,Math.Min((wa.Width-32)/(w.MinWidth-16),(wa.Height-52)/(w.MinHeight-40)));
        if(fit>0 && fit<1){
            ((FrameworkElement)w.Content).LayoutTransform=new ScaleTransform(fit,fit);
            w.MinWidth=(w.MinWidth-16)*fit+16;
            w.MinHeight=(w.MinHeight-40)*fit+40;
        }
        if(w.Width>wa.Width-16)w.Width=Math.Max(w.MinWidth,wa.Width-16);
        if(w.Height>wa.Height-12)w.Height=Math.Max(w.MinHeight,wa.Height-12);
        w.Left=Math.Max(wa.Left,wa.Left+(wa.Width-w.Width)/2);
        w.Top=Math.Max(wa.Top,wa.Top+(wa.Height-w.Height)/2);
    }

    static void DisableFocusVisuals(DependencyObject root){
        var fe=root as FrameworkElement;
        if(fe!=null)fe.FocusVisualStyle=null;
        int count=VisualTreeHelper.GetChildrenCount(root);
        for(int i=0;i<count;i++)DisableFocusVisuals(VisualTreeHelper.GetChild(root,i));
    }

    void PersistOption(bool startup,Action update,string feedback){
        update();
        if(loadError!=null){
            ShowToast("选项已应用，请先保存热点凭据以持久化");
            return;
        }
        settings.Save(startup);
        ShowToast(feedback);
    }

    void UpdateNotePlaceholder(){
        C<TextBlock>("NotePlaceholder").Visibility=string.IsNullOrEmpty(Box("Note").Text)?Visibility.Visible:Visibility.Collapsed;
    }

    static Brush BrushOf(string hex){return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));}

    void ApplyTitleBarTheme(){
        try{
            var hwnd=new WindowInteropHelper(w).Handle;
            if(hwnd==IntPtr.Zero)return;
            int darkVal=isDark?1:0;
            if(DwmSetWindowAttribute(hwnd,20,ref darkVal,sizeof(int))!=0)
                DwmSetWindowAttribute(hwnd,19,ref darkVal,sizeof(int));
        }catch{}
    }

    void ApplyTheme(){
        bool dark=settings.Theme==2;
        if(settings.Theme==0)
            dark=Convert.ToInt32(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","AppsUseLightTheme",1))==0;
        isDark=dark;
        string[] keys={
            "WinBg","CardBg","CardBorder","TextPrimary","TextSecondary",
            "ControlBg","ControlHover","ControlPressed","ControlBorder",
            "InputBg","InputReadOnlyBg","InputBorder",
            "Accent","AccentText","AccentSoft",
            "ChartBg","ChartGrid","RowHover","ScrollThumb","ScrollThumbHover"
        };
        var colors=dark?new[]{
            "#202020","#2B2B2B","#3A3A3A","#F3F3F3","#A6A6A6",
            "#333333","#3D3D3D","#282828","#484848",
            "#242424","#232323","#464646",
            "#60A5FA","#111827","#1E3A5F",
            "#22252A","#32363E","#353535","#555961","#747985"
        }:new[]{
            "#F3F3F3","#FFFFFF","#E5E5E5","#1A1A1A","#5F6368",
            "#FBFBFB","#F3F3F3","#EAEAEA","#D4D4D4",
            "#FFFFFF","#F7F7F7","#CFCFCF",
            "#2563EB","#FFFFFF","#EFF6FF",
            "#F9FAFB","#E5E7EB","#F4F5F7","#C2C5CA","#9BA0A8"
        };
        for(int i=0;i<keys.Length;i++)w.Resources[keys[i]]=BrushOf(colors[i]);
        ApplyTitleBarTheme();
    }

    void ThemeChanged(object sender,UserPreferenceChangedEventArgs args){
        if(settings.Theme==0)w.Dispatcher.BeginInvoke(new Action(ApplyTheme));
    }

    bool Dirty {get{return Box("Ssid").Text!=settings.Ssid||Secret()!=settings.Password;}}

    void Edited(){
        bool dirty=Dirty;
        bool pending=running && (settings.Ssid!=activeName||settings.Password!=activeSecret);
        bool showSave=dirty||loadError!=null;
        B("Save").Visibility=showSave?Visibility.Visible:Visibility.Collapsed;
        B("Save").IsEnabled=!busy && showSave;
        Text("ChangeHint",running?(dirty?"有未保存更改":pending?"已保存，重启后生效":"已生效"):(dirty?"未保存":"已保存"));
        B("Restart").Content=running&&(dirty||pending)?"应用并重启":"重启";
        UpdateQrPreview();
    }

    string Secret(){return Box("Plain").Visibility==Visibility.Visible?Box("Plain").Text:C<PasswordBox>("Secret").Password;}

    void Reveal(){
        var box=Box("Plain");var secret=C<PasswordBox>("Secret");
        bool show=box.Visibility!=Visibility.Visible;
        if(show)box.Text=secret.Password;else{secret.Password=box.Text;box.Clear();}
        box.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        secret.Visibility=show?Visibility.Collapsed:Visibility.Visible;
        B("Reveal").Content=show?"隐藏":"显示";
        Edited();
    }

    Settings Credentials(){
        var next=new Settings{Ssid=Box("Ssid").Text,Password=Secret(),Login=settings.Login,Auto=settings.Auto,Tray=settings.Tray,Theme=settings.Theme,HideQr=settings.HideQr,ShutdownChoice=settings.ShutdownChoice,Uplink=settings.Uplink};
        next.Validate();return next;
    }

    void SaveCredentials(bool notify){
        var next=Credentials();
        next.Save(false);settings=next;loadError=null;
        if(Box("Plain").Visibility==Visibility.Visible)Reveal();
        Edited();
        if(notify){
            ShowToast("热点名称和密码已保存");
        }
    }

    void UpdateQrPreview(){
        var card=C<Border>("QrCard");
        B("Privacy").Content=settings.HideQr?"显示二维码":"隐藏二维码";
        card.Cursor=settings.HideQr?Cursors.Arrow:Cursors.Hand;
        card.ToolTip=settings.HideQr?"点击上方按钮显示二维码":"点击放大二维码";
        card.Background=settings.HideQr?(Brush)w.FindResource("ChartBg"):Brushes.White;
        C<StackPanel>("QrHidden").Visibility=settings.HideQr?Visibility.Visible:Visibility.Collapsed;
        if(settings.HideQr){
            C<Image>("QrPreview").Source=null;
            lastQrSsid=lastQrSecret=null;
            C<StackPanel>("QrPreviewPanel").Visibility=Visibility.Collapsed;
            C<TextBlock>("QrErrorText").Visibility=Visibility.Collapsed;
            return;
        }
        string ssid,pass;
        if(running){
            ssid=activeName;
            pass=activeSecret;
        }else{
            try{
                var next=Credentials();
                ssid=next.Ssid;
                pass=next.Password;
            }catch{
                C<StackPanel>("QrPreviewPanel").Visibility=Visibility.Collapsed;
                C<TextBlock>("QrErrorText").Visibility=Visibility.Visible;
                return;
            }
        }
        C<StackPanel>("QrPreviewPanel").Visibility=Visibility.Visible;
        C<TextBlock>("QrErrorText").Visibility=Visibility.Collapsed;
        Text("QrCaption",running?"当前热点 · 点击放大":"扫码连 Wi-Fi");
        if(ssid==lastQrSsid && pass==lastQrSecret)return;
        try{
            C<Image>("QrPreview").Source=WifiQr.Create(ssid,pass,1);
            lastQrSsid=ssid;
            lastQrSecret=pass;
        }catch{
            C<StackPanel>("QrPreviewPanel").Visibility=Visibility.Collapsed;
            C<TextBlock>("QrErrorText").Visibility=Visibility.Visible;
        }
    }

    void ShowQr(){
        if(busy)return;
        var next=running?null:Credentials();
        string ssid=running?activeName:next.Ssid;
        var img=new Image{Width=272,Height=272,Source=WifiQr.Create(ssid,running?activeSecret:next.Password)};
        RenderOptions.SetBitmapScalingMode(img,BitmapScalingMode.NearestNeighbor);
        var panel=new StackPanel{Margin=new Thickness(16)};
        panel.Children.Add(img);
        panel.Children.Add(new TextBlock{
            Text="Wi-Fi: "+ssid,
            Foreground=BrushOf("#222222"),
            FontWeight=FontWeights.SemiBold,
            FontSize=13,
            HorizontalAlignment=HorizontalAlignment.Center,
            Margin=new Thickness(0,10,0,0)
        });
        var dialog=new Window{
            Owner=w,
            Title=ssid+" · 扫码连接",
            Content=panel,
            Background=Brushes.White,
            SizeToContent=SizeToContent.WidthAndHeight,
            ResizeMode=ResizeMode.NoResize,
            WindowStartupLocation=WindowStartupLocation.CenterOwner
        };
        dialog.ShowDialog();
    }

    void Show(){
        w.Show();
        if(w.WindowState==WindowState.Minimized)w.WindowState=WindowState.Normal;
        w.Activate();
        w.Focus();
    }

    void Hide(bool fromClose){
        if(Box("Plain").Visibility==Visibility.Visible)Reveal();
        w.Hide();
        if(fromClose && !trayHintShown && tray!=null){
            trayHintShown=true;
            tray.ShowBalloonTip(2500,"澄空热点已最小化到托盘","程序继续在后台运行，双击托盘图标可恢复界面，右键可完全退出。",Forms.ToolTipIcon.Info);
        }
    }

    void SetupTray(){
        var menu=new Forms.ContextMenuStrip();
        menu.Items.Add("显示主界面",null,(s,e)=>Show());
        trayToggle=new Forms.ToolStripMenuItem("开启热点",null,(s,e)=>Safe(()=>Control(running||needsStop||retry!=DateTime.MaxValue?"stop":"start")));
        trayRestart=new Forms.ToolStripMenuItem("重启热点",null,(s,e)=>Safe(()=>Control("restart")));
        menu.Items.Add(trayToggle);menu.Items.Add(trayRestart);
        menu.Items.Add("扫码连接",null,(s,e)=>Safe(()=>{Show();ShowQr();}));
        cancelTimer=menu.Items.Add("取消定时关机",null,(s,e)=>Safe(CancelShutdown));
        cancelTimer.Visible=false;
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出并停止热点",null,(s,e)=>Quit());
        tray=new Forms.NotifyIcon{ContextMenuStrip=menu};
        tray.DoubleClick+=(s,e)=>Show();
        Render();
        tray.Visible=true;
    }

    public void Run(Application app,string[] args){
        using(stoppedIcon=new StatusIcon(false))
        using(runningIcon=new StatusIcon(true))
            RunWindow(app,args);
    }

    void RunWindow(Application app,string[] args){
        SetupTray();
        SystemEvents.UserPreferenceChanged+=ThemeChanged;
        var thread=new Thread(()=>{foreach(var action in commands.GetConsumingEnumerable())action();}){IsBackground=true};
        thread.SetApartmentState(ApartmentState.MTA);thread.Start();
        bool loginLaunch=args.Contains("--login")&&settings.Tray;
        EventHandler first=null;
        first=(s,e)=>{w.ContentRendered-=first;if(loginLaunch)Hide(false);};
        w.ContentRendered+=first;
        timer.Start();
        if(loadError==null && settings.Auto)w.Dispatcher.BeginInvoke(new Action(()=>Safe(()=>Control("start"))),DispatcherPriority.ApplicationIdle);
        try{app.Run(w);}finally{SystemEvents.UserPreferenceChanged-=ThemeChanged;tray.Dispose();commands.CompleteAdding();}
    }

    Task Dispatch(Action action){
        var signal=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.Add(()=>{try{action();signal.SetResult(true);}catch(Exception ex){signal.SetException(ex);}});
        return signal.Task;
    }

    void ChangeUplink(){
        var picker=Check("FollowTun");
        var mode=picker.IsChecked==true?UplinkMode.Auto:UplinkMode.Regular;
        if(mode==settings.Uplink)return;
        if(busy||closing||closed){picker.IsChecked=settings.Uplink==UplinkMode.Auto;return;}
        try{Settings.SaveUplink(mode);}
        catch{picker.IsChecked=settings.Uplink==UplinkMode.Auto;throw;}
        settings.Uplink=mode;
        if(running)Control("uplink");
        else engine.SetUplink(mode);
    }

    async void Control(string op,bool recovery=false,Guid confirmed=default(Guid)){
        if(busy||closed)return;
        try{
            if(op=="stop" && retry!=DateTime.MaxValue && !running && !needsStop){
                retry=DateTime.MaxValue;Hint("已取消自动恢复");ShowToast("已取消自动恢复");Render();return;
            }
            retry=DateTime.MaxValue;
            if(!recovery && (op=="start"||op=="restart"))SaveCredentials(false);
            busy=true;Render();
            if(op=="uplink"||op=="repair"){
                Hint(op=="repair"?"正在复核并修复共享…":"正在切换共享网络…",60);
                var mode=settings.Uplink;
                try{
                    if(op=="repair")await Dispatch(()=>engine.RepairSharing(confirmed));
                    else await Dispatch(()=>engine.SetUplink(mode));
                    Hint(engine.Status);
                }finally{
                    needsStop=engine.CleanupPending;
                    Sync();
                }
                return;
            }
            Hint(op=="stop"?"正在撤销本次共享并停止热点…":op=="restart"?"正在重启热点…":"正在创建热点并检测网络出口…",60);
            string ssid=settings.Ssid,pass=settings.Password;
            try{
                if(op!="start"){adapter=null;metrics.Sample(null);}
                await Dispatch(()=>{
                    if(op!="start")engine.Stop();
                    if(op!="stop")engine.Start(ssid,pass);
                });
                needsStop=false;
                if(op!="stop"){
                    activeName=ssid;activeSecret=pass;
                    uptime.Restart();
                    Array.Clear(down,0,60);Array.Clear(up,0,60);
                    Array.Clear(sampleTimes,0,60);
                }
                Hint(engine.Status);
                ShowToast(op=="stop"?"热点已停止":op=="restart"?"热点已重启":"热点已开启");
            }catch(Exception ex){
                if(stoppingForShutdown)CancelShutdown();
                needsStop=engine.CleanupPending;Error(ex);
            }
            Sync();
        }catch(Exception e){Error(e);}
        finally{
            busy=false;
            if(!closed){
                Render();
                if(closing){
                    if(needsStop){closing=false;Show();Hint("清理未确认，请查看日志并重试停止",30);}
                    else if(running)Control("stop");else Close();
                }
            }
        }
    }

    void Sync(){
        running=engine.Running;adapter=engine.AdapterId;source=engine.Source;status=engine.Status;
        repairId=engine.RepairCandidate?.Id??Guid.Empty;
        repairName=engine.RepairCandidate?.Name;
        if(!running){uptime.Reset();metrics.Sample(null);activeSecret=null;}
    }

    async void Refresh(){
        if(busy||refreshing||!running)return;
        refreshing=true;
        try{await Dispatch(engine.Refresh);if(!busy&&!closed)Sync();}
        catch(Exception ex){
            if(!busy&&!closed){
                Sync();Log("[异常] "+ex.Message);needsStop=engine.CleanupPending;
                if(needsStop){Hint("共享清理未完成，请点击重试清理",30);return;}
                Hint("热点中断，15 秒后尝试恢复",14);retry=DateTime.UtcNow.AddSeconds(15);
            }
        }finally{refreshing=false;}
    }

    void Quit(){
        if(closed||closing)return;
        if(plan!=null)CancelShutdown();
        closing=true;retry=DateTime.MaxValue;
        if(!busy){if(running||needsStop)Control("stop");else Close();}
    }

    public void EndSession(){
        if(plan!=null)CancelShutdown();
        if(!closed && (running||needsStop||busy))try{Dispatch(engine.Stop).Wait(4500);}catch{}
        metrics.Dispose();
    }

    void Close(){closed=true;timer.Stop();toastTimer.Stop();metrics.Dispose();w.Close();}

    void Tick(){
        if(closed)return;
        if(plan!=null)CheckShutdown(DateTime.UtcNow,RequestShutdown);
        if(!busy && DateTime.UtcNow>=retry)Control("start",true);
        if(++tick%5==0)Refresh();
        metrics.Sample(adapter);
        if(metrics.Warning!=warning){warning=metrics.Warning;if(!string.IsNullOrEmpty(warning))Log("[提示] "+warning);}
        Array.Copy(down,1,down,0,59);Array.Copy(up,1,up,0,59);
        Array.Copy(sampleTimes,1,sampleTimes,0,59);sampleTimes[59]=metrics.SampleTime;
        down[59]=metrics.DownRate;up[59]=metrics.UpRate;
        if(notice>0)notice--;
        if(notice==0)Hint(!string.IsNullOrEmpty(warning)?warning:status,0);
        Render();
        Draw();
    }

    static string Size(double bytes){
        string[] units={"B","KB","MB","GB","TB"};
        int i=0;while(bytes>=1000 && i<4){bytes/=1000;i++;}
        return bytes.ToString(i==0?"0":"0.##")+" "+units[i];
    }

    void Render(){
        bool pending=retry!=DateTime.MaxValue;
        bool activeOrPending=running||needsStop||pending;

        Text("State",busy?"处理中...":running?"运行中":pending?"等待恢复":needsStop?"清理待重试":"已停止");
        C<Border>("StateBadge").Background=BrushOf(busy||pending?"#D97706":running?"#16A34A":needsStop?"#DC2626":"#6E7681");
        Check("FollowTun").IsEnabled=!busy&&!closing;
        B("RepairSharing").Visibility=running&&repairId!=Guid.Empty?Visibility.Visible:Visibility.Collapsed;
        B("RepairSharing").IsEnabled=!busy&&!closing&&!refreshing;
        var sourceLabel=C<TextBlock>("Source");
        sourceLabel.Visibility=running?Visibility.Visible:Visibility.Collapsed;
        sourceLabel.Text=source;
        sourceLabel.ToolTip=source;

        Edited();
        foreach(string field in new[]{"Ssid","Secret","Plain","Random","Reveal"})
            C<FrameworkElement>(field).IsEnabled=!busy;

        B("StartBtn").Content=busy&&!running?"启动中...":"开启热点";
        B("StartBtn").IsEnabled=!busy && !activeOrPending;

        B("StopBtn").Content=pending?"取消恢复":needsStop?"重试清理":"停止";
        B("StopBtn").IsEnabled=!busy && activeOrPending;

        B("Restart").IsEnabled=!busy && running;

        Text("DownRate",Size(metrics.DownRate)+"/s");
        Text("UpRate",Size(metrics.UpRate)+"/s");
        Text("Session",Size(metrics.Up+metrics.Down));
        Text("Total",Size(metrics.Total));
        Text("Count",metrics.Devices.Count.ToString());
        var peerHint=C<TextBlock>("PeerHint");
        peerHint.Text=string.IsNullOrEmpty(metrics.Warning)?"悬停查看详情 · 点击添加备注":metrics.Warning;
        peerHint.ToolTip=string.IsNullOrEmpty(metrics.Warning)?"↓ 下载，↑ 上传。本次和累计均为设备收发总量。":metrics.Warning;

        var elapsed=uptime.Elapsed;
        Text("Uptime",running?string.Format("{0:00}:{1:00}:{2:00}",(int)elapsed.TotalHours,elapsed.Minutes,elapsed.Seconds):"--");

        C<StackPanel>("EmptyPeers").Visibility=metrics.Devices.Count==0?Visibility.Visible:Visibility.Collapsed;
        if(Peers.ItemsSource!=metrics.Devices){
            var mac=(Peers.SelectedItem as Peer)?.Mac;
            changingSelection=true;Peers.ItemsSource=metrics.Devices;
            Peers.SelectedItem=metrics.Devices.FirstOrDefault(p=>p.Mac==mac);
            changingSelection=false;
            bool selected=Peers.SelectedItem!=null;
            C<Grid>("NoteBar").Visibility=selected?Visibility.Visible:Visibility.Collapsed;
            if(!selected)Box("Note").Clear();
            UpdateNotePlaceholder();
        }
        B("SaveNote").IsEnabled=Peers.SelectedItem!=null;

        UpdateStatusIcon();
        if(tray!=null){
            string tip=running?"澄空热点 · ↓ "+Size(metrics.DownRate)+"/s ↑ "+Size(metrics.UpRate)+"/s":"澄空热点 · 已停止";
            tray.Text=tip.Length>63?tip.Substring(0,63):tip;
            trayToggle.Text=activeOrPending?(pending?"取消恢复":needsStop?"重试清理":"停止热点"):"开启热点";
            trayToggle.Enabled=!busy;
            trayRestart.Enabled=running&&!busy;
        }
    }

    void UpdateStatusIcon(){
        var icon=running?runningIcon:stoppedIcon;
        if(icon==null)return;
        if(tray!=null && tray.Icon!=icon.Tray)tray.Icon=icon.Tray;
    }

    void InspectSample(double x){
        var plot=C<Grid>("Plot");
        double width=plot.ActualWidth;
        if(width<1)return;
        int i=Math.Max(0,Math.Min(59,(int)Math.Round(x*59/width)));
        double point=width*i/59;
        var at=sampleTimes[i];
        var marker=C<FrameworkElement>("Marker");
        var bubble=C<Border>("Bubble");
        C<Canvas>("Probe").Visibility=Visibility.Visible;
        marker.Height=plot.ActualHeight;
        Canvas.SetLeft(marker,Math.Min(width-1,point));
        Text("SampleTime",at==default(DateTime)?"暂无采样":at.ToString("HH:mm:ss"));
        Text("SampleDown",at==default(DateTime)?"":"下载  "+Size(down[i])+"/s");
        Text("SampleUp",at==default(DateTime)?"":"上传  "+Size(up[i])+"/s");
        bubble.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        double bw=bubble.Width;
        Canvas.SetLeft(bubble,point+bw+10<width?point+7:Math.Max(0,point-bw-7));
        Canvas.SetTop(bubble,Math.Max(0,(plot.ActualHeight-bubble.DesiredSize.Height)/2));
    }
    void Draw(){
        var plot=C<Grid>("Plot");
        double width=plot.ActualWidth,h=Math.Max(1,plot.ActualHeight-4);
        double scale=Math.Max(1000,Math.Max(up.Max(),down.Max())*1.12);
        if(width<1)return;
        var a=new PointCollection();var b=new PointCollection();
        for(int i=0;i<60;i++){
            double x=width*i/59.0;
            a.Add(new Point(x,2+h*(1-down[i]/scale)));
            b.Add(new Point(x,2+h*(1-up[i]/scale)));
        }
        C<System.Windows.Shapes.Polyline>("DownLine").Points=a;
        C<System.Windows.Shapes.Polyline>("UpLine").Points=b;
        var fill=a.Clone();fill.Add(new Point(width,h+3));fill.Add(new Point(0,h+3));
        C<System.Windows.Shapes.Polygon>("Fill").Points=fill;
        if(plot.IsMouseOver)InspectSample(Mouse.GetPosition(plot).X);
    }
}
