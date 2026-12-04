using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using NbtReady;

namespace NbtReadyMac;
public sealed class NetworkScope
{
    [DllImport("/usr/lib/libSystem.B.dylib",SetLastError=true)] private static extern uint if_nametoindex(string name);
    [DllImport("/usr/lib/libSystem.B.dylib",SetLastError=true)] private static extern int setsockopt(int fd,int level,int option,ref uint value,uint size);
    public string Name {get;}
    public NetworkScope(string name)
    {
        Name=name;
        if(name.Length>0&&!NetworkInterface.GetAllNetworkInterfaces().Any(x=>x.Name==name&&x.OperationalStatus==OperationalStatus.Up&&x.GetIPProperties().UnicastAddresses.Any(a=>a.Address.AddressFamily==AddressFamily.InterNetwork)))
            throw new InvalidOperationException("所选网卡当前没有可用 IPv4 地址，请插好 ENET 网卡并刷新网卡列表。");
    }
    public static object[] Inventory()=>NetworkInterface.GetAllNetworkInterfaces()
        .Where(x=>x.OperationalStatus==OperationalStatus.Up&&x.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
        .Select(x=>new{name=x.Name,description=x.Description,addresses=x.GetIPProperties().UnicastAddresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork).Select(a=>a.Address.ToString()).ToArray()})
        .Where(x=>x.addresses.Length>0).Cast<object>().ToArray();
    public Socket Socket(SocketType type,ProtocolType protocol)
    {
        var socket=new Socket(AddressFamily.InterNetwork,type,protocol);
        if(Name.Length==0)return socket;
        uint index=if_nametoindex(Name);
        if(index==0||setsockopt((int)socket.Handle,0,25,ref index,4)!=0)
        {socket.Dispose();throw new IOException("无法将连接绑定到所选网卡（"+Name+"）。");}
        return socket;
    }
    public async Task Probe(string address)
    {
        using var socket=Socket(SocketType.Stream,ProtocolType.Tcp);using var timeout=new CancellationTokenSource(3000);
        await socket.ConnectAsync(IPAddress.Parse(SshWire.IPv4(address)),6801,timeout.Token);
    }
    public async Task<string?> Discover(string host)
    {
        host=SshWire.IPv4(host);
        using var route=Socket(SocketType.Dgram,ProtocolType.Udp);route.Connect(IPAddress.Parse(host),9);
        var local=(IPEndPoint)route.LocalEndPoint!;
        using var socket=Socket(SocketType.Dgram,ProtocolType.Udp);socket.EnableBroadcast=true;socket.Bind(new IPEndPoint(local.Address,0));
        string address=local.Address.ToString().StartsWith("169.254.")?"169.254.255.255":"255.255.255.255";
        await socket.SendToAsync(Convert.FromHexString("000000000011"),SocketFlags.None,new IPEndPoint(IPAddress.Parse(address),6811));
        using var timeout=new CancellationTokenSource(2000);byte[] data=new byte[1024];
        try
        {
            while(true)
            {
                var r=await socket.ReceiveFromAsync(data,SocketFlags.None,new IPEndPoint(IPAddress.Any,0),timeout.Token);
                string sender=((IPEndPoint)r.RemoteEndPoint).Address.ToString();
                if(r.ReceivedBytes<6||sender==host)continue;
                if(BinaryPrimitives.ReadUInt32BigEndian(data)!=(uint)r.ReceivedBytes-6||BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4))!=0x11)continue;
                string text=Encoding.ASCII.GetString(data,0,r.ReceivedBytes);
                if(text.Contains("DIAGADR")&&text.Contains("BMWVIN"))return SshWire.IPv4(sender);
            }
        }
        catch(OperationCanceledException){return null;}
    }
    public async Task Reset(string address)
    {
        using var socket=Socket(SocketType.Stream,ProtocolType.Tcp);using var timeout=new CancellationTokenSource(6000);
        await socket.ConnectAsync(IPAddress.Parse(SshWire.IPv4(address)),6801,timeout.Token);
        using var stream=new NetworkStream(socket,false);
        await stream.WriteAsync(Convert.FromHexString("000000040001f4631101"),timeout.Token);
        for(int i=0;i<8;i++)
        {
            byte[] h=new byte[6];await stream.ReadExactlyAsync(h,timeout.Token);
            uint length=BinaryPrimitives.ReadUInt32BigEndian(h);ushort type=BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(4));
            if(length is <2 or >256)throw new IOException("网关返回长度异常，未确认重启。");
            byte[] body=new byte[length];await stream.ReadExactlyAsync(body,timeout.Token);
            if(type==2)continue;
            if(type==1&&body.Length>=4&&body.AsSpan(0,4).SequenceEqual(Convert.FromHexString("63f45101")))return;
            if(type==1&&body.Length>=5&&body.AsSpan(0,4).SequenceEqual(Convert.FromHexString("63f47f11")))
            {if(body[4]==0x78)continue;throw new IOException("网关拒绝重启："+body[4].ToString("x2"));}
        }
        throw new IOException("网关没有确认重启。");
    }
}
public sealed class BoundRelay : IDisposable
{
    private readonly TcpListener listener=new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource stop=new();
    private Socket? upstream;private TcpClient? downstream;
    private readonly Task task;
    public int Port=>((IPEndPoint)listener.LocalEndpoint).Port;
    public BoundRelay(NetworkScope scope,string host,int port,Action<string>? error=null)
    {
        listener.Start(1);
        task=Task.Run(async()=>
        {
            try
            {
                downstream=await listener.AcceptTcpClientAsync(stop.Token);
                upstream=scope.Socket(SocketType.Stream,ProtocolType.Tcp);upstream.NoDelay=true;
                using var connection=new CancellationTokenSource(8000);
                await upstream.ConnectAsync(IPAddress.Parse(SshWire.IPv4(host)),port,connection.Token);
                using var remote=new NetworkStream(upstream,false);var local=downstream.GetStream();
                var outward=local.CopyToAsync(remote,stop.Token);var inward=remote.CopyToAsync(local,stop.Token);
                await Task.WhenAny(outward,inward);
            }
            catch(Exception e){if(!stop.IsCancellationRequested)error?.Invoke(e.GetType().Name+": "+e.Message);}
            finally{upstream?.Dispose();downstream?.Dispose();listener.Stop();}
        });
    }
    public void Dispose(){stop.Cancel();listener.Stop();upstream?.Dispose();downstream?.Dispose();}
}
