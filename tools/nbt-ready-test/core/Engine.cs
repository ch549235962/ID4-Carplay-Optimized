using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NbtReady;
public sealed record CheckResult(int Pid,string HmiHash,bool Compatible,bool PluginLoaded,bool Initialized,string Version);
public sealed class Engine(IWire wire,SessionLog log)
{
    public const string ExpectedHmi="554b67d4d6317cfb1715d544874fae8ddd2c975be503c9e2514e2dc2f3a0d693";
    public const string RemoteRoot="/fs/ram3/NbtReadyTest";
    public bool BusyCritical {get;private set;}
    public bool RecoveryRequired {get;private set;}
    public bool EventPosted {get;private set;}
    public CheckResult? LastCheck {get;private set;}
    public static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    public static bool HasPhase(string jsonl,string phase)=>jsonl.Split('\n').Any(line=>
    {
        try{return JsonDocument.Parse(line).RootElement.GetProperty("phase").GetString()==phase;}catch{return false;}
    });
    public static byte[] Payload(string name)
    {
        var a=typeof(Engine).Assembly;var resource=a.GetManifestResourceNames().Single(x=>x.EndsWith("."+name,StringComparison.Ordinal));
        using var s=a.GetManifestResourceStream(resource)!;using var m=new MemoryStream();s.CopyTo(m);return m.ToArray();
    }
    private async Task<Reply> Run(string label,string command,byte[]? input=null,int max=4*1024*1024,int seconds=20,bool check=true)
    {
        log.Write(label,"开始："+label);
        try
        {
            var r=await wire.Run(command,input,max,seconds);
            log.Write(label,"完成："+label,new{exit_code=r.Code,output_bytes=r.Output.Length,input_bytes=input?.Length??0});
            if(!string.IsNullOrWhiteSpace(r.Error))log.Save(label+"-stderr.txt",r.Error);
            if(check&&r.Code!=0)throw new IOException("车机命令失败："+label+"（退出码 "+r.Code+"），请导出日志。");
            return r;
        }
        catch(Exception e){log.Write(label,"步骤失败："+label,new{error_type=e.GetType().Name});throw;}
    }
    private async Task<bool> Exists(string path)=> (await Run("file-check","test -f "+path,check:false)).Code==0;
    private void SaveState(string phase,object? extra=null)=>log.Save("summary.json",JsonSerializer.Serialize(new{version="0.1.0",phase,check=LastCheck,event_posted=EventPosted,recovery_required=RecoveryRequired,real_vehicle_post_verified=false,extra},new JsonSerializerOptions{WriteIndented=true}));
    public async Task<CheckResult> Check()
    {
        SaveState("checking");
        var id=await Run("identity","uname -s; uname -m; uname -r; id -u");log.Save("identity.txt",id.Text);
        var parts=id.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length!=4||parts[0]!="QNX"||parts[1] is not ("x86pc" or "x86" or "i386")||!parts[2].StartsWith("6.5")||parts[3]!="0")throw new InvalidOperationException("需要原始 HU_NBT、QNX 6.5 x86 和 root 权限。");
        var args=await Run("hmi-arguments","pidin -p HmiMain3D arguments");log.Save("hmi-arguments.txt",args.Text);
        var rows=Regex.Matches(args.Text,@"(?m)^\s*(\d+)\s+(\S*/HmiMain3D)(?:\s|$)");
        if(rows.Count!=1)throw new InvalidOperationException("无法唯一识别 HmiMain3D，未进行补发。");
        int pid=int.Parse(rows[0].Groups[1].Value);string path=rows[0].Groups[2].Value;
        if(path is not ("/opt/hmi/bin/zipped/HmiMain3D" or "/boot/bin/HmiMain3D"))throw new InvalidOperationException("HMI 路径不匹配。");
        var hmi=await Run("hmi-hash","cat "+path,max:32*1024*1024,seconds:40);string hash=Hash(hmi.Output);
        var version=await Run("hmi-version","cat /opt/hmi/data/ro/version.txt",check:false);log.Save("hmi-version.txt",version.Text);
        var memory=await Run("hmi-memory","pidin -p "+pid+" memory");log.Save("hmi-memory.txt",memory.Text);
        bool loaded=memory.Text.Contains("NbtAndroidAuto.so",StringComparison.Ordinal);
        bool initialized=await Exists("/fs/ram3/nbt-aa-hidden");
        var slog=await Run("boot-slog","sloginfo",max:8*1024*1024,check:false);log.Save("boot-slog.txt",slog.Text);
        var plugin=await Run("plugin-files","ls -l /var/opt/hmi/data/rw/Plugins/NbtAndroidAuto",check:false);log.Save("plugin-files.txt",plugin.Text);
        LastCheck=new(pid,hash,hash==ExpectedHmi,loaded,initialized,version.Text.Trim());
        log.Write("checked",hash==ExpectedHmi?"HMI 版本匹配。":"HMI 版本不匹配，补发功能锁定。",LastCheck);
        SaveState("checked");return LastCheck;
    }
    private async Task Put(string name)
    {
        if(name is not ("ready_agent" or "libnbt_ready_once.so"))throw new InvalidOperationException("Payload name rejected");
        byte[] data=Payload(name);
        var manifest=JsonDocument.Parse(Payload("manifest.json"));
        var expected=manifest.RootElement.GetProperty("files").EnumerateArray().Single(x=>x.GetProperty("file").GetString()==name);
        if(Hash(data)!=expected.GetProperty("sha256").GetString())throw new IOException("内置测试文件校验失败。");
        string path=RemoteRoot+"/"+name;
        await Run("path-check","test ! -L "+path);
        await Run("upload-"+name.Replace('.','-'),"cat > "+path,data);
        var read=await Run("verify-"+name.Replace('.','-'),"cat "+path,max:1024*1024);
        if(!data.AsSpan().SequenceEqual(read.Output))throw new IOException("临时测试文件回读不一致，未执行。");
        await Run("chmod","chmod 700 "+path);
    }
    public async Task PostOnce(Func<Task> recover)
    {
        EventPosted=false;RecoveryRequired=false;
        var state=await Check();
        if(!state.Compatible)throw new InvalidOperationException("版本不匹配。仅支持已经验证的 Build 103 主程序。");
        if(state.PluginLoaded||state.Initialized)throw new InvalidOperationException("插件已经加载或已初始化，不重复补发。请查看菜单并导出日志。");
        var manifest=JsonDocument.Parse(Payload("official-plugin-hashes.json"));
        foreach(var file in manifest.RootElement.EnumerateArray())
        {
            string name=file.GetProperty("name").GetString()!;
            var data=await Run("plugin-hash-"+Regex.Replace(name,"[^a-zA-Z0-9-]","-"),"cat /var/opt/hmi/data/rw/Plugins/NbtAndroidAuto/"+name,max:1024*1024);
            if(Hash(data.Output)!=file.GetProperty("sha256").GetString())throw new InvalidOperationException("插件文件不是本工具验证过的官方 2026.11.28 原包："+name);
        }
        await Run("ram-directory","test ! -L "+RemoteRoot+" && mkdir -p "+RemoteRoot+" && chmod 700 "+RemoteRoot);
        string attempt=RemoteRoot+"/attempt-"+state.Pid+".json";
        if(await Exists(attempt))throw new InvalidOperationException("此 HMI 进程已经尝试过测试，未重复补发。请先导出日志；正常重启后可重新检查。");
        await Put("ready_agent");await Put("libnbt_ready_once.so");
        var inspect=await Run("native-inspect",RemoteRoot+"/ready_agent --inspect "+state.Pid,check:false);
        log.Save("native-inspect.jsonl",inspect.Text);
        if(inspect.Code!=0||!HasPhase(inspect.Text,"inspection_passed"))throw new InvalidOperationException("运行时检查未通过，未接管 HMI。请导出日志。");
        string token=Guid.NewGuid().ToString("N");
        await Run("attempt-record","set -C; cat > "+attempt,Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{token,pid=state.Pid,hmi=state.HmiHash})));
        // A prior arm cannot be reused by the freshly loaded module.
        await Run("clear-arm","rm -f "+RemoteRoot+"/arm");
        BusyCritical=true;bool contextRestored=false;bool loadMayHaveRun=false;
        try
        {
            SaveState("loading-temporary-module");loadMayHaveRun=true;
            var loaded=await Run("native-load",RemoteRoot+"/ready_agent --load-once "+state.Pid,seconds:18,check:false);
            log.Save("native-load.jsonl",loaded.Text);
            if(loaded.Code!=90&&!HasPhase(loaded.Text,"loading_temporary_module")&&!loaded.Text.Contains("recovery_required",StringComparison.Ordinal))loadMayHaveRun=false;
            contextRestored=HasPhase(loaded.Text,"debug_detached_hmi_running")||!loadMayHaveRun;
            if(loaded.Code==90||!contextRestored)throw new IOException("HMI 调试状态未确认恢复。");
            if(loaded.Code!=0||!HasPhase(loaded.Text,"module_loaded_unarmed"))throw new InvalidOperationException("临时模块未加载；没有补发事件。请导出日志。");
            var waiting=await Run("module-waiting","cat "+RemoteRoot+"/module-"+state.Pid+".jsonl",check:false);
            if(!HasPhase(waiting.Text,"loaded_waiting_for_arm"))
            {
                await Task.Delay(600);waiting=await Run("module-waiting-retry","cat "+RemoteRoot+"/module-"+state.Pid+".jsonl",check:false);
            }
            if(!HasPhase(waiting.Text,"loaded_waiting_for_arm"))throw new IOException("未确认模块就绪，未发送触发指令。");
            SaveState("arming-once");
            await Run("arm-once","cat > "+RemoteRoot+"/arm",Encoding.ASCII.GetBytes(state.Pid+" "+token+"\n"));
            string module="";
            for(int i=0;i<25;i++)
            {
                await Task.Delay(400);
                var r=await Run("module-result","cat "+RemoteRoot+"/module-"+state.Pid+".jsonl",check:false);module=r.Text;
                log.Save("module-result.jsonl",module);
                if(HasPhase(module,"posted")){EventPosted=true;break;}
                if(new[]{"guard_rejected","display_not_ready","already_ready","event_invalid","post_rejected","arm_timeout_no_event","proc_read_failed"}.Any(p=>HasPhase(module,p)))break;
            }
            log.Write("post-result",EventPosted?"原生队列已接受一次就绪事件。":"没有确认事件入队；不自动重试。",new{event_posted=EventPosted});
            await Task.Delay(1500);
            var after=await Run("after-memory","pidin -p "+state.Pid+" memory");log.Save("after-memory.txt",after.Text);
            bool initialized=await Exists("/fs/ram3/nbt-aa-hidden");bool plugin=after.Text.Contains("NbtAndroidAuto.so",StringComparison.Ordinal);
            var slog=await Run("after-slog","sloginfo",max:8*1024*1024,check:false);log.Save("after-slog.txt",slog.Text);
            SaveState(EventPosted&&plugin&&initialized?"plugin-initialized":"not-confirmed",new{plugin_loaded=plugin,initialized});
            if(!EventPosted||!plugin||!initialized)throw new InvalidOperationException("测试结束，但未确认插件初始化成功。不要重复点击；请导出日志。");
            log.Write("complete","插件已加载并生成初始化标记。请到车机“多媒体”查看菜单；手机连接尚未验证。");
        }
        catch
        {
            if(loadMayHaveRun&&!contextRestored)
            {
                RecoveryRequired=true;SaveState("recovery-required");log.Write("recovery","调用状态不完整，尝试通过已确认的网关恢复主机。");
                try{await recover();log.Write("recovery","网关已确认重启；测试不会自动重试。");}
                catch(Exception e){log.Write("recovery-failed","未能确认重启。请使用 iDrive 正常重启方式恢复，保留供电并导出日志。",new{error_type=e.GetType().Name});}
            }
            throw;
        }
        finally {BusyCritical=false;}
    }
}
