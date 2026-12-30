using System.Runtime.InteropServices;
using AlphaAITracker.Service;
using client.Core;
using Xunit;

namespace client.Tests;

[Collection("webcam-shared-memory")]
public class VisionHostTests
{
    [Theory]
    [InlineData("TESTINTG", null, null, true)]        // default pilot list
    [InlineData("testintg", null, null, true)]        // name case does not matter
    [InlineData("CAU-933C46", null, null, false)]     // every other PC: unchanged
    [InlineData("CAU-933C46", "true", null, true)]    // explicit on
    [InlineData("TESTINTG", "false", null, false)]    // explicit off wins over the list
    [InlineData("TESTINTG", "0", null, false)]
    [InlineData("PC-A", null, "PC-B, pc-a", true)]    // own list
    [InlineData("TESTINTG", null, "PC-B", false)]     // own list replaces the default
    public void Pilot_switch(string pc, string? flag, string? pcs, bool expected) =>
        Assert.Equal(expected, VisionHostWorker.Enabled(pc, flag, pcs));

    [Fact]
    public void Global_writer_without_privilege_fails_quietly()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Ordinary user (tests): no SeCreateGlobalPrivilege → not ready, no exception. As SYSTEM it
        // works; either way it must never throw.
        using var w = new WebcamSharedMemoryWriter(global: true);
        _ = w.IsReady;
    }

    [Fact]
    public void Tracker_picture_is_not_reported_as_vision_host()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var writer = new WebcamSharedMemoryWriter();
        var bytes = new byte[4 * 4 * 3];
        var h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { Assert.True(writer.WriteFrame(4, 4, h.AddrOfPinnedObject(), 12)); }
        finally { h.Free(); }

        using var reader = new WebcamSharedMemoryReader();
        Assert.True(reader.TryReadLatest(out var mat));
        mat?.Dispose();
        Assert.False(reader.LastFromVisionHost);
        Assert.False(WebcamSharedMemoryReader.IsVisionHostActive());
    }
}

public class GateHandoffTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 9, 0, 0, DateTimeKind.Utc);

    [Fact] public void Same_employee_account_and_fresh() =>
        Assert.True(client.Services.FaceVerify.GateHandoff.Matches("E1", "umer", Now.AddSeconds(-40), "e1", "UMER", Now));

    [Fact] public void Other_employee_is_refused() =>
        Assert.False(client.Services.FaceVerify.GateHandoff.Matches("E2", "umer", Now, "E1", "umer", Now));

    [Fact] public void Other_windows_account_is_refused() =>
        Assert.False(client.Services.FaceVerify.GateHandoff.Matches("E1", "sohaib", Now, "E1", "umer", Now));

    [Fact] public void Older_than_two_minutes_is_refused() =>
        Assert.False(client.Services.FaceVerify.GateHandoff.Matches("E1", "umer", Now.AddMinutes(-3), "E1", "umer", Now));

    [Fact] public void Future_match_beyond_clock_slack_is_refused() =>
        Assert.False(client.Services.FaceVerify.GateHandoff.Matches("E1", "umer", Now.AddMinutes(2), "E1", "umer", Now));

    [Fact] public void Without_the_vision_host_the_face_check_stays() =>
        Assert.False(client.Services.FaceVerify.GateHandoff.TryConsume("E1", "umer", visionHostLive: false, Now));

    [Fact]
    public void Parses_the_service_file()
    {
        var (emp, user, at) = client.Services.FaceVerify.GateHandoff.Parse(
            "{\"employeeId\":\"E1\",\"windowsUser\":\"umer\",\"atUtc\":\"2026-12-30T09:00:00Z\"}");
        Assert.Equal("E1", emp);
        Assert.Equal("umer", user);
        Assert.Equal(Now, at);
    }
}

