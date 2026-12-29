using BayControl.Host.Services;

namespace BayControl.Tests;

public class PairingServiceTests
{
    [Fact]
    public void PickLanIp_prefers_the_routed_adapter_over_virtual_ones_listed_first()
    {
        var ip = PairingService.PickLanIp(
        [
            new LanAddress("172.28.160.1", HasGateway: false, IsVirtual: true),
            new LanAddress("169.254.10.20", HasGateway: false, IsVirtual: false),
            new LanAddress("10.8.0.2", HasGateway: true, IsVirtual: true),
            new LanAddress("192.168.1.40", HasGateway: true, IsVirtual: false),
        ]);

        Assert.Equal("192.168.1.40", ip);
    }

    [Fact]
    public void PickLanIp_uses_an_adapter_without_a_gateway_when_that_is_all_there_is()
    {
        Assert.Equal("192.168.0.5", PairingService.PickLanIp([new LanAddress("192.168.0.5", false, false)]));
        Assert.Equal("127.0.0.1", PairingService.PickLanIp([]));
    }

    [Theory]
    [InlineData("vEthernet (WSL) Hyper-V Virtual Ethernet Adapter", true)]
    [InlineData("VirtualBox Host-Only Network", true)]
    [InlineData("Wi-Fi Intel(R) Wi-Fi 6E AX211 160MHz", false)]
    [InlineData("Ethernet Realtek PCIe GbE Family Controller", false)]
    public void LooksVirtual_recognizes_common_adapters(string name, bool expected)
    {
        Assert.Equal(expected, PairingService.LooksVirtual(name));
    }
}
