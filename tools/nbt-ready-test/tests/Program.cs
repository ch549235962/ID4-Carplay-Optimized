using NbtReady;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Renci.SshNet;
using Renci.SshNet.Security;

if(args.Length>0&&args[0]=="--live-vm")
{
    if(args.Length!=4)throw new ArgumentException("Live VM test requires log root, key path and expected host key");
    using var key=new PrivateKeyFile(args[2]);
    var info=new ConnectionInfo("127.0.0.1",2227,"root",new PrivateKeyAuthenticationMethod("root",new LegacyKey(key))){Timeout=TimeSpan.FromSeconds(8)};
    using var client=new SshClient(info);
    client.HostKeyReceived+=(_,e)=>e.CanTrust=SshWire.Fingerprint(e.HostKey)==args[3];
    await client.ConnectAsync(CancellationToken.None);
    using var wire=new SshWire(client);using var liveLog=new SessionLog(args[1]);liveLog.Written+=Console.WriteLine;
    var engine=new Engine(wire,liveLog);
    await engine.PostOnce(()=>throw new Exception("VM recovery unexpectedly requested"));
    Assert(engine.EventPosted,"shared Windows engine posted once on live QNX");
    string zip=Path.Combine(args[1],"live-vm-logs.zip");if(File.Exists(zip))File.Delete(zip);liveLog.Export(zip);
    Console.WriteLine("LIVE_VM_LOGS "+liveLog.Folder);return;
}

static void Assert(bool value,string name){if(!value)throw new Exception("FAILED: "+name);Console.WriteLine("PASS "+name);}
string root=Path.Combine(Path.GetTempPath(),"nbt-ready-tests-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
using(var log=new SessionLog(root))
{
    const string secret="DO_NOT_EXPORT_ROOT_SECRET";
    log.Write("auth","password="+secret,new{password=secret,nested=new{passphrase=secret}});
    log.Save("fixture.json",JsonSerializer.Serialize(new{password=secret,stage="testing"}));
    string zip=Path.Combine(root,"logs.zip");log.Export(zip);
    using var archive=ZipFile.OpenRead(zip);
    Assert(archive.Entries.Any(x=>x.Name=="operations.log"),"human-readable log exported");
    foreach(var entry in archive.Entries)
    {
        using var reader=new StreamReader(entry.Open());string body=reader.ReadToEnd();
        Assert(!body.Contains(secret),"no password in "+entry.Name);
        if(entry.Name.EndsWith(".jsonl"))foreach(string line in body.Split('\n',StringSplitOptions.RemoveEmptyEntries))JsonDocument.Parse(line).Dispose();
        if(entry.Name.EndsWith(".json"))JsonDocument.Parse(body).Dispose();
    }
}
Assert(Engine.HasPhase("{\"phase\":\"posted\"}\n","posted"),"explicit posted phase recognized");
Assert(!Engine.HasPhase("{\"phase\":\"not_posted\",\"note\":\"posted\"}\n","posted"),"failed phase cannot be treated as success");
using(var log=new SessionLog(root))
using(var fake=new WrongVersionWire())
{
    var e=new Engine(fake,log);bool rejected=false;
    try{await e.PostOnce(()=>throw new Exception("Recovery must not run for version mismatch"));}
    catch(InvalidOperationException){rejected=true;}
    Assert(rejected&&fake.Writes==0,"wrong HMI rejected before any remote write");
    Assert(!e.EventPosted&&!e.RecoveryRequired,"wrong HMI does not claim post or reboot");
}
foreach(string name in new[]{"ready_agent","libnbt_ready_once.so"})
{
    byte[] data=Engine.Payload(name);Assert(data.AsSpan(0,7).SequenceEqual(new byte[]{127,69,76,70,1,1,1}),"ELF32 QNX payload embedded: "+name);
    var m=JsonDocument.Parse(Engine.Payload("manifest.json"));var x=m.RootElement.GetProperty("files").EnumerateArray().Single(x=>x.GetProperty("file").GetString()==name);
    Assert(Engine.Hash(data)==x.GetProperty("sha256").GetString(),"payload digest: "+name);
}
if(Environment.GetEnvironmentVariable("NBT_TEST_HMI_PATH") is string fixture)
{
    byte[] hmi=File.ReadAllBytes(fixture);
    Assert(Engine.Hash(hmi)==Engine.ExpectedHmi,"private local HMI fixture matches verified build");
    foreach(string mode in new[]{"guard-rejection","loader-incomplete"})
    {
        using var log=new SessionLog(root);using var fake=new FailureWire(hmi,mode);
        var e=new Engine(fake,log);int resets=0;bool failed=false;
        try{await e.PostOnce(()=>{resets++;return Task.CompletedTask;});}catch{failed=true;}
        Assert(failed&&fake.Arms==0&&!e.EventPosted,"failure cannot arm or report success: "+mode);
        Assert(resets==(mode=="loader-incomplete"?1:0),"recovery only for incomplete loader: "+mode);
        Assert(!e.BusyCritical,"critical-operation flag cleared: "+mode);
    }
}
Console.WriteLine("ALL TESTS PASSED");
sealed class WrongVersionWire : IWire
{
    public int Writes;
    public Task<Reply> Run(string command,byte[]? input=null,int limit=0,int seconds=0)
    {
        if(input!=null)Writes++;
        string output=command switch
        {
            "uname -s; uname -m; uname -r; id -u"=>"QNX\nx86pc\n6.5.0\n0\n",
            "pidin -p HmiMain3D arguments"=>"pid Arguments\n4242 /opt/hmi/bin/zipped/HmiMain3D -c\n",
            "cat /opt/hmi/bin/zipped/HmiMain3D"=>"unsupported firmware",
            "cat /opt/hmi/data/ro/version.txt"=>"Build 999",
            _=>""
        };
        return Task.FromResult(new Reply(command.StartsWith("test -f")?1:0,Encoding.UTF8.GetBytes(output),""));
    }
    public void Dispose(){}
}
sealed class LegacyKey(PrivateKeyFile key) : IPrivateKeySource
{
    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms=>key.HostKeyAlgorithms.Where(x=>x.Name=="ssh-rsa").ToArray();
}
sealed class FailureWire(byte[] hmi,string mode) : IWire
{
    private readonly Dictionary<string,byte[]> files=new();
    public int Arms;
    public Task<Reply> Run(string command,byte[]? input=null,int limit=0,int seconds=0)
    {
        byte[] data=[];int code=0;
        if(input!=null)
        {
            string path=command[(command.IndexOf('>')+1)..].Trim();files[path]=input;
            if(path.EndsWith("/arm"))Arms++;
        }
        else if(command=="uname -s; uname -m; uname -r; id -u")data=Encoding.UTF8.GetBytes("QNX\nx86pc\n6.5.0\n0\n");
        else if(command=="pidin -p HmiMain3D arguments")data=Encoding.UTF8.GetBytes("pid Arguments\n4242 /opt/hmi/bin/zipped/HmiMain3D -c\n");
        else if(command=="cat /opt/hmi/bin/zipped/HmiMain3D")data=hmi;
        else if(command.StartsWith("test -f "))code=files.ContainsKey(command[8..])?0:1;
        else if(command.StartsWith("cat /var/opt/hmi/data/rw/Plugins/NbtAndroidAuto/"))
        {
            string p=Environment.GetEnvironmentVariable("NBT_TEST_PLUGIN_PATH")??throw new Exception("Missing private test plugin fixture");
            data=File.ReadAllBytes(Path.Combine(p,command.Split('/').Last()));
        }
        else if(command.Contains("ready_agent --inspect"))data=Encoding.UTF8.GetBytes("{\"phase\":\"inspection_passed\"}\n");
        else if(command.Contains("ready_agent --load-once"))
        {
            code=mode=="loader-incomplete"?90:1;
            data=Encoding.UTF8.GetBytes(mode=="loader-incomplete"?"{\"phase\":\"loading_temporary_module\"}\n{\"phase\":\"gateway_reset_required\"}\n":"{\"phase\":\"guard_rejected\"}\n");
        }
        else if(command.StartsWith("cat ")&&files.TryGetValue(command[4..],out byte[]? stored))data=stored;
        return Task.FromResult(new Reply(code,data,""));
    }
    public void Dispose(){}
}
