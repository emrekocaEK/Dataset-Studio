using System.Net;
using System.Net.Sockets;
using DatasetStudio.Web.Hosting;

namespace DatasetStudio.Tests.Unit.Web;

public sealed class PortSelectorTests
{
    [Fact]
    public void PickPort_ReturnsPreferredPort_WhenFree()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var selected = PortSelector.PickPort(freePort);

        Assert.Equal(freePort, selected);
    }

    [Fact]
    public void PickPort_ReturnsZero_WhenPortIsInUse()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var busyPort = ((IPEndPoint)occupied.LocalEndpoint).Port;

        var selected = PortSelector.PickPort(busyPort);

        Assert.Equal(0, selected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(70000)]
    public void PickPort_ReturnsZero_ForInvalidPorts(int invalidPort)
    {
        Assert.Equal(0, PortSelector.PickPort(invalidPort));
    }
}
