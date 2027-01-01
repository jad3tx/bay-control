using BayControl.Host.Models;
using BayControl.Host.Services;

namespace BayControl.Tests;

public class InputInjectorTests
{
    [Theory]
    [InlineData("a", 0x41)]
    [InlineData("m", 0x4D)]
    [InlineData("esc", 0x1B)]
    [InlineData("f3", 0x72)]
    [InlineData("left", 0x25)]
    [InlineData("[", 0xDB)]
    [InlineData("oem_4", 0xDB)]
    public void MapKey_known_keys(string key, int expected)
    {
        Assert.Equal((ushort)expected, InputInjector.MapKey(key));
    }

    [Fact]
    public void MapKey_rejects_unknown()
    {
        Assert.Throws<ArgumentException>(() => InputInjector.MapKey("not-a-key"));
    }

    [Theory]
    [InlineData(0, 35)]
    [InlineData(250, 250)]
    [InlineData(60000, 2000)]
    public void HoldDuration_follows_profile_within_limits(int holdMs, int expected)
    {
        Assert.Equal(expected, InputInjector.HoldDuration(new ActionMapping { HoldMs = holdMs }));
    }

    [Theory]
    [InlineData(0x11, false)] // Ctrl: extended would be Right Ctrl
    [InlineData(0x12, false)] // Alt: extended would be AltGr
    [InlineData(0x25, true)]  // Left arrow: not extended would be numpad 4
    public void IsExtended_only_for_navigation_keys(int vk, bool expected)
    {
        Assert.Equal(expected, InputInjector.IsExtended((ushort)vk));
    }
}
