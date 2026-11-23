using client.Services.ScreenGuard;
using Xunit;

namespace client.Tests;

/// <summary>ScreenGuard pure parts: geometry / Stage 2 rules (Python parity) and the session state machine.</summary>
public class ScreenGuardFlowTests
{
    [Theory]
    [InlineData(0, "00m00s")]
    [InlineData(84.2, "01m24s")]
    [InlineData(3725, "01h02m05s")]
    public void FmtHms_matches_python(double s, string expected) => Assert.Equal(expected, SgGeometry.FmtHms(s));

    [Fact]
    public void Stage2_flat_phone_at_bottom_is_desk_rest()
    {
        // 1280x720 frame, wide-flat phone near the bottom.
        var phone = new Xywhn(0.5, 0.9, 0.2, 0.05);
        Assert.Equal("SAFE: DESK REST", SgGeometry.Stage2SafeReason(phone, Array.Empty<Xywhn>(), 1280, 720));
    }

    [Fact]
    public void Stage2_upright_phone_beside_head_is_ear_call()
    {
        var face = new Xywhn(0.5, 0.3, 0.12, 0.2);
        var phone = new Xywhn(0.5 + 0.06, 0.3, 0.03, 0.12); // beside, same height, tall
        Assert.Equal("SAFE: EAR CALL", SgGeometry.Stage2SafeReason(phone, new[] { face }, 1280, 720));
    }

    [Fact]
    public void Stage2_phone_held_in_front_goes_to_stage3()
    {
        var face = new Xywhn(0.5, 0.3, 0.12, 0.2);
        var phone = new Xywhn(0.5, 0.55, 0.08, 0.14);
        Assert.Null(SgGeometry.Stage2SafeReason(phone, new[] { face }, 1280, 720));
    }

    [Fact]
    public void Kinematics_without_face_or_pose_use_training_defaults()
    {
        var v = SgGeometry.Compute14dKinematics(new Xywhn(0.5, 0.5, 0.1, 0.2), Array.Empty<Xywhn>(), Array.Empty<PosePerson>(), 640, 480);
        Assert.Equal(14, v.Length);
        Assert.Equal(new[] { 0f, 0.5f, 0.5f }, v[..3]);
        Assert.Equal(0.25f, v[5]);
        Assert.Equal(new[] { 2.0f, 0f, 2.5f, 0.5f, 0.5f, 0f, -0.45f }, v[7..]);
    }

    [Fact]
    public void Session_enter_absent_after_grace_then_return()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sg_test_" + Guid.NewGuid().ToString("N"));
        var events = new List<string>();
        try
        {
            var s = new SgSessionTracker(dir, Guid.NewGuid().ToString(), 1.5, e => events.Add(e.Event));
            var p01 = new TrackedFace { Pid = "P01", IsPrimary = true, FrontS = 1 };
            s.Update(p01, 0.5, 1.0);   // enter
            s.Update(null, 0.5, 1.5);  // within grace → still present
            Assert.Equal("PRESENT", s.State);
            s.Update(null, 0.5, 3.0);  // 2 s missing > 1.5 s grace → absent
            Assert.Equal("ABSENT", s.State);
            s.Update(p01, 0.5, 3.5);   // back
            var summary = s.Finalize(new Dictionary<string, double> { ["P01"] = 1.5 }, null);

            Assert.Equal(new[] { "SESSION_START", "PERSON_ENTER", "PERSON_ABSENT", "PERSON_RETURN", "SESSION_END" }, events);
            Assert.Equal(1.5, s.PresentTotalS, 3);
            Assert.Equal(0.5, s.AbsentTotalS, 3);
            Assert.True(File.Exists(Path.Combine(dir, "events.jsonl")));
            Assert.True(File.Exists(Path.Combine(dir, "session_segments.csv")));
            Assert.True(File.Exists(Path.Combine(dir, "session_summary.json")));
            Assert.Equal(3, (int)summary["num_segments"]!);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
