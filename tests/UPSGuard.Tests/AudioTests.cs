using UPSGuard.Core.Audio;

namespace UPSGuard.Tests;

public class AudioTests
{
    [Fact]
    public void Listing_playback_devices_does_not_throw()
    {
        var devices = new AudioSwitcher().Snapshot();
        Assert.NotNull(devices);
        foreach (var device in devices)
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Id));
            Assert.False(string.IsNullOrWhiteSpace(device.Label));
        }
    }

    [Fact]
    public void Out_of_range_index_reports_a_clear_error()
    {
        var switcher = new AudioSwitcher();
        var devices = switcher.Snapshot();
        var error = Assert.Throws<AudioSwitcher.AudioException>(
            () => switcher.Resolve(devices, (devices.Count + 50).ToString()));
        Assert.Contains("no device", error.Message);
    }

    [Fact]
    public void Name_fragment_resolves_or_reports_no_match()
    {
        var switcher = new AudioSwitcher();
        var devices = switcher.Snapshot();
        if (devices.Count == 0)
            return;

        var first = devices[0];
        var fragment = first.Name.Split(' ')[0];
        try
        {
            var match = switcher.Resolve(devices, fragment);
            Assert.NotNull(match);
        }
        catch (AudioSwitcher.AudioException ex)
        {
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
    }
}
