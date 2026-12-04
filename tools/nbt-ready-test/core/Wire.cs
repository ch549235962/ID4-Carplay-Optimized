using Renci.SshNet;
using Renci.SshNet.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace NbtReady;
public record Reply(int Code,byte[] Output,string Error)
{
    public string Text=>Encoding.UTF8.GetString(Output);
}
public interface IWire : IDisposable
{
    Task<Reply> Run(string command,byte[]? input=null,int limit=4*1024*1024,int seconds=20);
}
public sealed class SshWire(SshClient client) : IWire
{
    public async Task<Reply> Run(string command,byte[]? input=null,int limit=4*1024*1024,int seconds=20)
    {
        using var cmd=client.CreateCommand("export PATH=/boot/bin:/bin:/opt/sys/bin:/usr/bin; export LD_LIBRARY_PATH=/lib:/boot/lib:/opt/sys/lib:/opt/hmi/lib; "+command);
        cmd.CommandTimeout=TimeSpan.FromSeconds(seconds);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(seconds+2));
        var running=cmd.ExecuteAsync(timeout.Token);
        var stdout=ReadBounded(cmd.OutputStream,limit,timeout.Token);
        var stderr=ReadBounded(cmd.ExtendedOutputStream,256*1024,timeout.Token);
        if(input!=null)
        {
            using var stream=cmd.CreateInputStream();
            await stream.WriteAsync(input,timeout.Token);
        }
        await running;
        return new Reply(cmd.ExitStatus??-1,await stdout,Encoding.UTF8.GetString(await stderr));
    }
    private static async Task<byte[]> ReadBounded(Stream source,int maximum,CancellationToken token)
    {
        using var result=new MemoryStream();byte[] buffer=new byte[16384];int n;
        while((n=await source.ReadAsync(buffer,token))>0)
        {
            if(result.Length+n>maximum)throw new IOException("车机输出超过上限，操作已停止。");
            await result.WriteAsync(buffer.AsMemory(0,n),token);
        }
        return result.ToArray();
    }
    public void Dispose()=>client.Dispose();
    public static string Fingerprint(byte[] key)=>"SHA256:"+Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
    public static string IPv4(string value)
    {
        if(!IPAddress.TryParse(value,out var ip)||ip.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork)throw new InvalidOperationException("请输入 IPv4 地址。");
        var b=ip.GetAddressBytes();
        if(!(b[0]==127||b[0]==10||b[0]==169&&b[1]==254||b[0]==192&&b[1]==168||b[0]==172&&b[1]>=16&&b[1]<=31))throw new InvalidOperationException("测试工具仅连接本机或局域网地址。");
        return ip.ToString();
    }
    public static async Task<SshWire> Connect(string host,int port,string password,Func<string,bool> trust,SessionLog log)
    {
        host=IPv4(host);if(port is <1 or >65535)throw new InvalidOperationException("SSH 端口无效。");
        var info=new PasswordConnectionInfo(host,port,"root",password){Timeout=TimeSpan.FromSeconds(8),RetryAttempts=1};
        var ssh=new SshClient(info){KeepAliveInterval=TimeSpan.FromSeconds(5)};
        ssh.HostKeyReceived+=(_,e)=>{string fp=Fingerprint(e.HostKey);e.CanTrust=trust(fp);if(e.CanTrust)log.Write("host-key","车机 SSH 身份已核对。",new{host,port,fingerprint=fp});};
        try {await ssh.ConnectAsync(CancellationToken.None);}
        catch {ssh.Dispose();throw;}
        log.Write("connected","root SSH 已连接。",new{host,port});return new SshWire(ssh);
    }
}
