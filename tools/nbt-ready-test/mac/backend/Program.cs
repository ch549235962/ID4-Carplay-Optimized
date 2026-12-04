using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using NbtReady;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace NbtReadyMac;
internal static class Program
{
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern uint umask(uint mode);
    public static async Task Main(string[] args)
    {
        umask(0x3f);
        if(args.Length>0&&args[0]=="--vm-selftest"){await VmTest.Run(args);return;}
        using var server=new Server();await server.Run();
    }
}
internal sealed class Server : IDisposable
{
    private readonly string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Library","Application Support","NBT Ready Test");
    private readonly SessionLog log;
    private readonly Dictionary<string,string> pins;
    private readonly Dictionary<string,TaskCompletionSource<bool>> trust=new();
    private readonly object gate=new();private Task? active;
    private SshWire? wire;private BoundRelay? relay;private Engine? engine;private NetworkScope scope=new("");
    private string target="";
    private bool quitting;
    public Server()
    {
        log=new SessionLog(Path.Combine(root,"logs"));
        log.Written+=s=>Emit(new{type="log",text=s});
        try{pins=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(Path.Combine(root,"host-keys.json")))??new();}catch{pins=new();}
    }
    private void Emit(object value)
    {
        lock(gate)
        {
            try{Console.WriteLine(JsonSerializer.Serialize(value));Console.Out.Flush();}
            catch(IOException){/* The native frontend may have exited. Finish recovery and keep disk logs. */}
        }
    }
    private static string Get(JsonElement r,string key,string fallback="")=>r.TryGetProperty(key,out var x)?x.GetString()??fallback:fallback;
    private void Info(string id)=>Emit(new{type="result",id,ok=true,version="0.1.0",platform="macOS-arm64",logFolder=log.Folder,interfaces=NetworkScope.Inventory()});
    public async Task Run()
    {
        Emit(new{type="ready",version="0.1.0",logFolder=log.Folder});
        while(!quitting)
        {
            string? line=await Console.In.ReadLineAsync();if(line==null)break;
            if(line.Length>16384){Emit(new{type="error",message="请求过长。"});continue;}
            JsonElement request;
            try{request=JsonDocument.Parse(line).RootElement.Clone();}catch{Emit(new{type="error",message="无法识别控制消息。"});continue;}
            string op=Get(request,"op"),id=Get(request,"id");
            if(op=="trust-reply")
            {
                lock(gate)if(trust.Remove(Get(request,"challenge"),out var completion))completion.TrySetResult(request.TryGetProperty("accept",out var yes)&&yes.ValueKind==JsonValueKind.True);
                continue;
            }
            if(op=="info"){Info(id);continue;}
            if(active is {IsCompleted:false}){Emit(new{type="result",id,ok=false,message="正在完成本次操作，请稍候。"});continue;}
            active=Task.Run(()=>Handle(request,op,id));
        }
        // Do not abandon an active HMI debugger call when the frontend exits.
        if(active!=null)await active;
    }
    private bool Trust(string host,string fingerprint)
    {
        lock(gate)
        {
            if(pins.TryGetValue(host,out var previous))
            {
                if(previous==fingerprint)return true;
                log.Write("host-key-rejected","已保存的车机身份与当前不同，连接已拒绝。",new{host,previous,current=fingerprint});return false;
            }
        }
        string challenge=Guid.NewGuid().ToString("N");var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock(gate)trust[challenge]=completion;
        Emit(new{type="host-key",challenge,host,fingerprint});
        bool accepted=false;
        try{accepted=completion.Task.Wait(TimeSpan.FromSeconds(90))&&completion.Task.Result;}
        finally{lock(gate)trust.Remove(challenge);}
        if(accepted)
        {
            lock(gate)
            {
                pins[host]=fingerprint;Directory.CreateDirectory(root);
                string temp=Path.Combine(root,"host-keys.tmp");File.WriteAllText(temp,JsonSerializer.Serialize(pins));File.Move(temp,Path.Combine(root,"host-keys.json"),true);
            }
        }
        return accepted;
    }
    private void Disconnect(){wire?.Dispose();wire=null;engine=null;relay?.Dispose();relay=null;target="";}
    private async Task Handle(JsonElement request,string op,string id)
    {
        Emit(new{type="busy",value=true});
        try
        {
            if(op=="check")
            {
                string host=SshWire.IPv4(Get(request,"host"));int port=request.GetProperty("port").GetInt32();
                if(port is <1 or >65535)throw new InvalidOperationException("SSH 端口无效。");
                string iface=Get(request,"interface"),key=host+":"+port+":"+iface,secret=Get(request,"password");
                if(wire==null||target!=key||secret.Length>0)
                {
                    Disconnect();scope=new NetworkScope(iface);
                    log.Write("network","正在连接指定主机。",new{host,port,source_interface=iface.Length==0?"system-route":iface});
                    log.Save("network.json",JsonSerializer.Serialize(NetworkScope.Inventory(),new JsonSerializerOptions{WriteIndented=true}));
                    string connectHost=host;int connectPort=port;
                    if(iface.Length>0){relay=new BoundRelay(scope,host,port,error=>log.Write("network-error",error));connectHost="127.0.0.1";connectPort=relay.Port;}
                    try{wire=await SshWire.Connect(connectHost,connectPort,secret,fp=>Trust(host+":"+port,fp),log);}
                    catch{Disconnect();throw;}
                    finally{secret="";}
                    target=key;engine=new Engine(wire,log);
                }
                var result=await engine!.Check();string gateway=Get(request,"gateway");
                if(gateway.Length==0&&!IPAddress.IsLoopback(IPAddress.Parse(host)))
                {
                    try{gateway=await scope.Discover(host)??"";}
                    catch(Exception e){log.Write("gateway","未自动发现网关，可手动填写；未发送重启请求。",new{error_type=e.GetType().Name});}
                }
                string message=!result.Compatible?"HMI 版本不匹配，补发功能已锁定。":result.PluginLoaded||result.Initialized?"插件已加载或初始化，请查看菜单并导出日志。":"版本匹配，插件未加载。日志已保存。";
                Emit(new{type="result",id,ok=true,message,check=result,gateway,logFolder=log.Folder});
            }
            else if(op=="post")
            {
                if(engine==null)throw new InvalidOperationException("请先检查并连接主机。");
                if(!request.TryGetProperty("parked",out var parked)||parked.ValueKind!=JsonValueKind.True)throw new InvalidOperationException("请确认停车和实验恢复条件。");
                string gateway=SshWire.IPv4(Get(request,"gateway"));await scope.Probe(gateway);
                log.Write("gateway-probe","本车网关诊断端口可达；尚未发送重启请求。",new{gateway,source_interface=scope.Name});
                await engine.PostOnce(()=>scope.Reset(gateway));
                Emit(new{type="result",id,ok=true,message="插件初始化成功，请查看车机多媒体菜单。手机 CarPlay 连接仍需实测。",posted=engine.EventPosted,postFinished=true,logFolder=log.Folder});
            }
            else if(op=="export")
            {
                string path=Get(request,"path");
                if(!Path.IsPathFullyQualified(path)||!path.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("请选择 ZIP 文件保存位置。");
                if(File.Exists(path))throw new IOException("所选 ZIP 已存在，请换一个文件名。");
                log.Export(path);Emit(new{type="result",id,ok=true,message="日志 ZIP 已导出，可以发来分析。",path,logFolder=log.Folder});
            }
            else if(op=="reset")
            {
                string gateway=SshWire.IPv4(Get(request,"gateway"));log.Write("manual-reset","用户请求通过网关重启主机。",new{gateway});
                await scope.Reset(gateway);Disconnect();Emit(new{type="result",id,ok=true,message="网关已确认重启。等待主机启动后重新检查。",disconnected=true});
            }
            else if(op=="forget")
            {
                string host=SshWire.IPv4(Get(request,"host"));int port=request.GetProperty("port").GetInt32();
                lock(gate){pins.Remove(host+":"+port);Directory.CreateDirectory(root);File.WriteAllText(Path.Combine(root,"host-keys.json"),JsonSerializer.Serialize(pins));}
                Disconnect();log.Write("host-key-reset","已清除此地址保存的身份，下次连接需要重新核对。",new{host,port});
                Emit(new{type="result",id,ok=true,message="已重置此地址身份。",disconnected=true});
            }
            else if(op=="disconnect")
            {Disconnect();Emit(new{type="result",id,ok=true,message="已断开 SSH。",disconnected=true});}
            else if(op=="quit"){quitting=true;Emit(new{type="result",id,ok=true});}
            else throw new InvalidOperationException("未知操作。");
        }
        catch(Exception e)
        {
            string message=e switch
            {
                SshAuthenticationException=>"root 认证失败，请重新输入密码；密码未保存。",
                SshConnectionException=>"SSH 连接失败或身份核对未通过。请检查 ENET、网卡、IP 和 SSH。",
                OperationCanceledException or TimeoutException=>"操作超时。请保留日志，不要连续重复补发。",
                _=>SessionLog.Redact(e.Message)
            };
            log.Write("error",message,new{error_type=e.GetType().Name});
            log.Save("last-error.json",JsonSerializer.Serialize(new{time=DateTimeOffset.Now,type=e.GetType().Name,message}));
            Emit(new{type="result",id,ok=false,message,postFinished=op=="post",logFolder=log.Folder});
        }
        finally{Emit(new{type="busy",value=false});}
    }
    public void Dispose(){Disconnect();log.Dispose();}
}
internal sealed class LegacyKey(PrivateKeyFile key) : IPrivateKeySource
{
    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms=>key.HostKeyAlgorithms.Where(x=>x.Name=="ssh-rsa").ToArray();
}
internal static class VmTest
{
    public static async Task Run(string[] args)
    {
        if(args.Length!=4)throw new ArgumentException("VM test: log root, local key file, expected VM host key");
        using var key=new PrivateKeyFile(args[2]);using var relay=new BoundRelay(new NetworkScope("lo0"),"127.0.0.1",2227);
        var info=new ConnectionInfo("127.0.0.1",relay.Port,"root",new PrivateKeyAuthenticationMethod("root",new LegacyKey(key))){Timeout=TimeSpan.FromSeconds(8)};
        using var client=new SshClient(info);client.HostKeyReceived+=(_,e)=>e.CanTrust=SshWire.Fingerprint(e.HostKey)==args[3];
        await client.ConnectAsync(CancellationToken.None);using var wire=new SshWire(client);using var log=new SessionLog(args[1]);log.Written+=Console.WriteLine;
        var engine=new Engine(wire,log);await engine.PostOnce(()=>throw new Exception("Unexpected recovery in isolated VM"));
        if(!engine.EventPosted)throw new Exception("No event posted");
        string zip=Path.Combine(args[1],"mac-live-vm-logs.zip");if(File.Exists(zip))File.Delete(zip);log.Export(zip);
        Console.WriteLine("MAC_VM_PASSED "+log.Folder);
    }
}
