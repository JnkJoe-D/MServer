using System.Net;
using System.Net.Sockets;
using kcp2k;

namespace MServer.Online;

/// <summary>本机联调用 IPv4 环回监听，KCP 协议及连接仍由上游实现。</summary>
internal sealed class LoopbackKcpServer(
    Action<int> connected,
    Action<int, ArraySegment<byte>, KcpChannel> received,
    Action<int> disconnected,
    Action<int, ErrorCode, string> error,
    KcpConfig configuration)
    : KcpServer(connected, received, disconnected, error, configuration)
{
    public override void Start(ushort port)
    {
        if (socket != null)
            throw new InvalidOperationException("KCP 监听已启动。");

        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
            listener.Blocking = false;
            if (OperatingSystem.IsWindows())
            {
                // Windows 环回 UDP 收到端口不可达时保留共用监听 socket。
                const int suppressUdpReset = unchecked((int)0x9800000C);
                listener.IOControl(suppressUdpReset, [0, 0, 0, 0], null);
            }
            Common.ConfigureSocketBuffers(listener, config.RecvBufferSize, config.SendBufferSize);
            socket = listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }
}
