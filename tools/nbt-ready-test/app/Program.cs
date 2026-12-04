using NbtReady;
using Renci.SshNet.Common;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace NbtReadyWindows;
internal static class Program
{
    [STAThread] static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainWindow());
    }
}
internal sealed class MainWindow : Form
{
    private readonly TextBox host=new(){Text="169.254.199.99",Width=180};
    private readonly NumericUpDown port=new(){Minimum=1,Maximum=65535,Value=22,Width=90};
    private readonly TextBox password=new(){UseSystemPasswordChar=true,Width=220};
    private readonly TextBox gateway=new(){Width=180,PlaceholderText="检查时自动查找，也可填写"};
    private readonly CheckBox parked=new(){Text="已停车，允许本次实验及失败时通过网关重启车机",AutoSize=true};
    private readonly Button check=new(){Text="① 检查与记录",AutoSize=true};
    private readonly Button post=new(){Text="② 补发一次（实验）",AutoSize=true,Enabled=false};
    private readonly Button export=new(){Text="导出日志 ZIP",AutoSize=true};
    private readonly Button logs=new(){Text="打开日志文件夹",AutoSize=true};
    private readonly Button reset=new(){Text="重启主机恢复",AutoSize=true};
    private readonly Button forget=new(){Text="重置此地址身份",AutoSize=true};
    private readonly TextBox output=new(){Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false,Dock=DockStyle.Fill,Font=new Font("Consolas",10)};
    private readonly Label status=new(){Text="先连接 ENET 并检查。没有安装或修改自启动配置。",AutoSize=true,MaximumSize=new Size(900,0)};
    private readonly ProgressBar progress=new(){Dock=DockStyle.Fill,Height=8,Style=ProgressBarStyle.Continuous};
    private readonly SessionLog log=new();
    private readonly string pinsFile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NBTReadyTest","host-keys.json");
    private Dictionary<string,string> pins=new();
    private SshWire? wire;private Engine? engine;private bool busy;
    public MainWindow()
    {
        Text="NBT 菜单就绪测试 · Windows 实验版 0.1.0";
        Width=1020;Height=740;MinimumSize=new Size(900,640);StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Microsoft YaHei UI",10);AutoScaleMode=AutoScaleMode.Dpi;
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(16),ColumnCount=1,RowCount=7};
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,12));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        layout.Controls.Add(new Label{Text="NBT 菜单就绪测试",AutoSize=true,Font=new Font(Font.FontFamily,20,FontStyle.Bold),Margin=new Padding(0,0,0,8)},0,0);
        layout.Controls.Add(new Label{Text="支持已验证的 HU_NBT Build 103 与官方 2026.11.28 插件。补发会临时调试 HMI，失败时可能重启车机。请停车并保持稳定供电；实车补发尚未验证。",AutoSize=true,MaximumSize=new Size(940,0),ForeColor=Color.DarkRed,Margin=new Padding(0,0,0,12)},0,1);
        var fields=new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Fill,WrapContents=true,Margin=new Padding(0,0,0,8)};
        fields.Controls.AddRange([new Label{Text="主机 IP",AutoSize=true,Padding=new Padding(0,5,0,0)},host,new Label{Text="SSH 端口",AutoSize=true,Padding=new Padding(8,5,0,0)},port,new Label{Text="root 密码",AutoSize=true,Padding=new Padding(8,5,0,0)},password]);
        fields.Controls.Add(new Label{Text="网关 IP",AutoSize=true,Padding=new Padding(8,5,0,0)});fields.Controls.Add(gateway);
        layout.Controls.Add(fields,0,2);
        var actions=new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Fill,WrapContents=true,Margin=new Padding(0,0,0,8)};
        actions.Controls.AddRange([check,post,export,logs,reset,forget]);actions.SetFlowBreak(forget,true);actions.Controls.Add(parked);layout.Controls.Add(actions,0,3);
        layout.Controls.Add(status,0,4);layout.Controls.Add(progress,0,5);layout.Controls.Add(output,0,6);Controls.Add(layout);
        try{if(File.Exists(pinsFile))pins=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(pinsFile))??new();}catch{}
        log.Written+=s=>{if(!IsDisposed&&IsHandleCreated)BeginInvoke(()=>{output.AppendText(s+Environment.NewLine);output.SelectionStart=output.TextLength;output.ScrollToCaret();});};
        check.Click+=async(_,_)=>await RunCheck();post.Click+=async(_,_)=>await RunPost();
        export.Click+=(_,_)=>ExportLogs();logs.Click+=(_,_)=>Process.Start(new ProcessStartInfo(log.Folder){UseShellExecute=true});
        reset.Click+=async(_,_)=>await RunReset();forget.Click+=(_,_)=>Forget();
        parked.CheckedChanged+=(_,_)=>RefreshPost();host.TextChanged+=(_,_)=>InvalidateCheck();port.ValueChanged+=(_,_)=>InvalidateCheck();
        FormClosing+=(_,e)=>{if(busy){e.Cancel=true;status.Text="正在完成检查或恢复，请等待本次操作结束后关闭。";}};
        FormClosed+=(_,_)=>{wire?.Dispose();log.Dispose();};
        log.Write("ready","工具已打开。日志自动保存，不保存 root 密码。",new{folder=log.Folder});
    }
    private void InvalidateCheck(){if(!busy){engine=null;wire?.Dispose();wire=null;post.Enabled=false;}}
    private void RefreshPost()=>post.Enabled=!busy&&parked.Checked&&engine?.LastCheck is {Compatible:true,PluginLoaded:false,Initialized:false};
    private void SetBusy(bool value)
    {
        busy=value;check.Enabled=reset.Enabled=forget.Enabled=host.Enabled=port.Enabled=password.Enabled=gateway.Enabled=parked.Enabled=!value;
        progress.Style=value?ProgressBarStyle.Marquee:ProgressBarStyle.Continuous;RefreshPost();
    }
    private bool Trust(string address,string fingerprint)
    {
        if(InvokeRequired)return (bool)Invoke(()=>Trust(address,fingerprint));
        if(pins.TryGetValue(address,out string? previous))
        {
            if(previous==fingerprint)return true;
            log.Write("host-key-rejected","此地址的 SSH 身份发生变化，连接已拒绝。",new{address,previous,current=fingerprint});
            return false;
        }
        if(MessageBox.Show(this,"首次连接此主机，请核对 SSH 指纹：\n\n"+fingerprint+"\n\n确认这是你正在连接的车机？","核对车机身份",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return false;
        pins[address]=fingerprint;Directory.CreateDirectory(Path.GetDirectoryName(pinsFile)!);
        string temp=pinsFile+".tmp";File.WriteAllText(temp,JsonSerializer.Serialize(pins));File.Move(temp,pinsFile,true);return true;
    }
    private async Task RunCheck()
    {
        if(busy)return;SetBusy(true);string secret=password.Text;password.Clear();
        try
        {
            wire?.Dispose();wire=null;engine=null;
            string address=SshWire.IPv4(host.Text.Trim());int p=(int)port.Value;string key=address+":"+p;
            log.Save("network.json",JsonSerializer.Serialize(NetworkInterface.GetAllNetworkInterfaces().Select(n=>new{name=n.Name,status=n.OperationalStatus.ToString(),addresses=n.GetIPProperties().UnicastAddresses.Select(x=>x.Address.ToString()).ToArray()}),new JsonSerializerOptions{WriteIndented=true}));
            wire=await Task.Run(()=>SshWire.Connect(address,p,secret,fp=>Trust(key,fp),log));secret="";
            engine=new Engine(wire,log);var result=await engine.Check();
            if(string.IsNullOrWhiteSpace(gateway.Text))
            {
                try{string? found=await Gateway.Discover(address);if(found!=null){gateway.Text=found;log.Write("gateway","已找到车辆网关。",new{address=found});}}
                catch(Exception e){log.Write("gateway","未自动找到网关，可手动填写；未发送重启请求。",new{error_type=e.GetType().Name});}
            }
            status.Text=!result.Compatible?"HMI 版本不匹配：已锁定补发，请导出日志。":result.PluginLoaded||result.Initialized?"插件已加载或初始化，不需要重复补发；请查看菜单并导出日志。":"版本匹配，插件未加载。日志已保存；实验前需填写可用网关并勾选停车确认。";
        }
        catch(Exception e){HandleError(e);}
        finally{secret="";SetBusy(false);}
    }
    private async Task RunPost()
    {
        if(busy||engine==null||!parked.Checked)return;SetBusy(true);
        try
        {
            string gw=SshWire.IPv4(gateway.Text.Trim());await Gateway.Probe(gw);
            log.Write("gateway-probe","网关诊断端口可达，尚未发送重启请求。",new{gateway=gw});
            status.Text="正在执行一次性实验；请保持 ENET 和供电，暂时不要关闭程序。";
            await engine.PostOnce(()=>Gateway.Reset(gw));
            status.Text="插件初始化成功。请查看车机多媒体菜单；手机 CarPlay 连接仍需实测。请导出日志。";
        }
        catch(Exception e){HandleError(e);}
        finally{parked.Checked=false;SetBusy(false);post.Enabled=false;}
    }
    private async Task RunReset()
    {
        if(busy)return;
        if(MessageBox.Show(this,"将通过车辆网关重启 NBT。请确认车辆已停车、供电稳定，并先导出需要的日志。","重启主机恢复",MessageBoxButtons.OKCancel,MessageBoxIcon.Question)!=DialogResult.OK)return;
        SetBusy(true);
        try{string gw=SshWire.IPv4(gateway.Text.Trim());log.Write("manual-reset","用户请求通过网关重启。",new{gateway=gw});await Gateway.Reset(gw);status.Text="网关已确认重启。请等待主机启动后重新检查。";engine=null;wire?.Dispose();wire=null;}
        catch(Exception e){HandleError(e);}
        finally{SetBusy(false);}
    }
    private void HandleError(Exception error)
    {
        string message=error switch
        {
            SshAuthenticationException=>"root 认证失败，请重新输入密码；密码未保存。",
            SshConnectionException=>"SSH 连接失败或身份未通过核对。请检查 ENET、IP、SSH 和已保存指纹。",
            OperationCanceledException or TimeoutException=>"操作超时。请保留日志，不要连续重复补发。",
            _=>SessionLog.Redact(error.Message)
        };
        log.Write("error",message,new{error_type=error.GetType().Name});status.Text=message;
        log.Save("last-error.json",JsonSerializer.Serialize(new{time=DateTimeOffset.Now,type=error.GetType().Name,message}));
        MessageBox.Show(this,message+"\n\n日志已经保存，可点击“导出日志 ZIP”。","测试未完成",MessageBoxButtons.OK,MessageBoxIcon.Information);
    }
    private void ExportLogs()
    {
        using var dialog=new SaveFileDialog{Filter="诊断日志 ZIP|*.zip",FileName="NBT-ReadyTest-Logs-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".zip",InitialDirectory=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)};
        if(dialog.ShowDialog(this)!=DialogResult.OK)return;
        try{if(File.Exists(dialog.FileName))File.Delete(dialog.FileName);log.Export(dialog.FileName);status.Text="日志 ZIP 已导出，可以把它发来分析。";}catch(Exception e){HandleError(e);}
    }
    private void Forget()
    {
        if(busy)return;string key=host.Text.Trim()+":"+(int)port.Value;
        if(MessageBox.Show(this,"仅在确认已换车或 SSH 密钥确实更换时重置。重置后下次连接会重新核对指纹。","重置此地址身份",MessageBoxButtons.OKCancel,MessageBoxIcon.Question)!=DialogResult.OK)return;
        pins.Remove(key);Directory.CreateDirectory(Path.GetDirectoryName(pinsFile)!);File.WriteAllText(pinsFile,JsonSerializer.Serialize(pins));InvalidateCheck();log.Write("host-key-reset","已清除此地址保存的 SSH 身份。",new{address=key});
    }
}
