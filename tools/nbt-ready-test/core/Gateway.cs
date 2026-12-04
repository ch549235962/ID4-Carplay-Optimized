using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NbtReady;
public static class Gateway
{
    public static async Task<string?> Discover(string host)
    {
        host=SshWire.IPv4(host);
        using var route=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
        route.Connect(host,9);var local=(IPEndPoint)route.LocalEndPoint!;
        using var udp=new UdpClient(new IPEndPoint(local.Address,0));udp.EnableBroadcast=true;
        var broadcast=local.Address.ToString().StartsWith("169.254.")?"169.254.255.255":"255.255.255.255";
        await udp.SendAsync(Convert.FromHexString("000000000011"),new IPEndPoint(IPAddress.Parse(broadcast),6811));
        using var stop=new CancellationTokenSource(2000);
        try
        {
            while(!stop.IsCancellationRequested)
            {
                var r=await udp.ReceiveAsync(stop.Token);var b=r.Buffer;
                if(b.Length<6||r.RemoteEndPoint.Address.ToString()==host)continue;
                if(BinaryPrimitives.ReadUInt32BigEndian(b)!=(uint)b.Length-6||BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(4))!=0x11)continue;
                string text=Encoding.ASCII.GetString(b);if(text.Contains("DIAGADR")&&text.Contains("BMWVIN"))return SshWire.IPv4(r.RemoteEndPoint.Address.ToString());
            }
        }
        catch(OperationCanceledException){}
        return null;
    }
    public static async Task Probe(string host)
    {
        using var socket=new TcpClient();using var timeout=new CancellationTokenSource(3000);
        await socket.ConnectAsync(IPAddress.Parse(SshWire.IPv4(host)),6801,timeout.Token);
    }
    public static async Task Reset(string host)
    {
        using var timeout=new CancellationTokenSource(6000);using var client=new TcpClient();
        await client.ConnectAsync(IPAddress.Parse(SshWire.IPv4(host)),6801,timeout.Token);
        var stream=client.GetStream();await stream.WriteAsync(Convert.FromHexString("000000040001f4631101"),timeout.Token);
        for(int i=0;i<8;i++)
        {
            byte[] h=new byte[6];await stream.ReadExactlyAsync(h,timeout.Token);
            uint len=BinaryPrimitives.ReadUInt32BigEndian(h);ushort type=BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(4));
            if(len is <2 or >256)throw new IOException("网关响应长度异常。");
            byte[] data=new byte[len];await stream.ReadExactlyAsync(data,timeout.Token);
            if(type==2)continue;
            if(type==1&&data.Length>=4&&data.AsSpan(0,4).SequenceEqual(Convert.FromHexString("63f45101")))return;
            if(type==1&&data.Length>=5&&data.AsSpan(0,4).SequenceEqual(Convert.FromHexString("63f47f11")))
            {
                if(data[4]==0x78)continue;throw new IOException("网关拒绝重启："+data[4].ToString("x2"));
            }
        }
        throw new IOException("网关没有确认重启。");
    }
}
