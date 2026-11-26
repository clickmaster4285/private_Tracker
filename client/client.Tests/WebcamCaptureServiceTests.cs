using client.Configuration;
using client.Core;
using client.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace client.Tests;

public class WebcamCaptureServiceTests
{
    private static ShiftUnlockGate.Schedule Sched(string pattern, params string[] holidays) =>
        new("UTC",
            ShiftUnlockGate.ParsePattern(pattern),
            new HashSet<string>(holidays));

    private const string WeekdayDay = """{"mon":"09:00-17:00","tue":"09:00-17:00","wed":"09:00-17:00","thu":"09:00-17:00","fri":"09:00-17:00"}""";

    private static DateTimeOffset At(int day, int h, int m = 0) => new(2026, 11, day, h, m, 0, TimeSpan.Zero);

    [Fact]
    public void ShiftGate_ControlsWebcamState()
    {
        var sched = Sched(WeekdayDay);

        // Inside shift: allowed -> webcam should remain on
        var inShift = ShiftUnlockGate.Evaluate(At(19, 10, 0), sched);
        Assert.True(inShift.Allowed);

        // Outside shift: not allowed -> webcam must turn off
        var outShift = ShiftUnlockGate.Evaluate(At(19, 18, 0), sched);
        Assert.False(outShift.Allowed);
    }

    [Fact]
    public void AppConfig_WebcamSettings_HaveSensibleDefaults()
    {
        var config = new AppConfig();
        Assert.True(config.WebcamEnabled);
        Assert.Equal(15, config.WebcamFps);
        Assert.Equal("split", config.StreamDefaultSource);
    }

    [Fact]
    public void ScreenCaptureService_IncludesWebcamAndSplitMonitors()
    {
        var config = new AppConfig
        {
            StreamEnabled = true,
            WebcamEnabled = true,
            StreamDefaultSource = "webcam",
        };

        var service = new ScreenCaptureService(
            config,
            NullLogger<ScreenCaptureService>.Instance,
            webcam: null);

        var monitors = service.GetMonitors();
        Assert.NotEmpty(monitors);

        if (OperatingSystem.IsWindows())
        {
            var webcam = monitors.FirstOrDefault(m => m.Name == "Webcam");
            Assert.NotNull(webcam);
            Assert.False(webcam.IsPrimary);
            Assert.Equal(640, webcam.Width);
            Assert.Equal(480, webcam.Height);

            var split = monitors.FirstOrDefault(m => m.Name == "Screen + Webcam");
            Assert.NotNull(split);
            Assert.False(split.IsPrimary);
            Assert.True(split.Width >= 640);
            Assert.True(split.Height >= 360);

            Assert.Equal(webcam.Index, service.SelectedMonitorIndex);
        }
    }

    [Fact]
    public void ScreenCaptureService_DefaultSplit_SelectsComposite()
    {
        var config = new AppConfig
        {
            StreamEnabled = true,
            WebcamEnabled = true,
            StreamDefaultSource = "split",
        };

        var service = new ScreenCaptureService(
            config,
            NullLogger<ScreenCaptureService>.Instance,
            webcam: null);

        if (OperatingSystem.IsWindows())
        {
            var split = service.GetMonitors().FirstOrDefault(m => m.Name == "Screen + Webcam");
            Assert.NotNull(split);
            Assert.Equal(split.Index, service.SelectedMonitorIndex);
        }
    }

    [Fact]
    public void ScreenCaptureService_DefaultScreen_SelectsPrimaryDisplay()
    {
        var config = new AppConfig
        {
            StreamEnabled = true,
            WebcamEnabled = true,
            StreamDefaultSource = "screen",
        };

        var service = new ScreenCaptureService(
            config,
            NullLogger<ScreenCaptureService>.Instance,
            webcam: null);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(0, service.SelectedMonitorIndex);
        }
    }
}
