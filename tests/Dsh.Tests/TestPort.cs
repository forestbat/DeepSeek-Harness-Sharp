using System.Net;
using System.Net.Sockets;

namespace Dsh.Tests;

/** 端口分配: 让内核挑一个当前空闲的 loopback TCP 端口。 */
internal static class TestPort
{
    /** 先绑 0 再放开, 避免用例之间抢固定端口。 */
    public static int FreeLoopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
