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
    public void Stage2_v31_second_ear_call_rule_near_square_phone_beside_head()
    {
        // v3.1 added: 0.45 <= dx <= 1.20, dy <= 0.28, aspect >= 0.85 (a phone held flatter at the ear).
        var face = new Xywhn(0.5, 0.3, 0.12, 0.2);
        var phone = new Xywhn(0.5 + 0.12, 0.3 + 0.02, 0.05, 0.09); // dx = 1.0 face widths, ar = 1.0
        Assert.Equal("SAFE: EAR CALL", SgGeometry.Stage2SafeReason(phone, new[] { face }, 1280, 720));
    }

    [Fact]
    public void StreakGate_watch_on2_off5_hysteresis()
    {
        var g = new SgStreakGate(2, 5);
        Assert.False(g.Update(true));
        Assert.True(g.Update(true));          // 2 hits in a row → on
        for (var i = 0; i < 4; i++) Assert.True(g.Update(false)); // 4 misses: still on
        Assert.False(g.Update(false));        // 5th miss → off
        Assert.False(g.Update(true));
        g.Reset();
        Assert.Equal(0, g.Pos);
    }

    private static PosePerson Person(double wristX, double wristY, double elbowX, double elbowY, double w = 1280, double h = 720)
    {
        var p = new PosePerson { Bbox = new Xywhn(0.5, 0.5, 0.4, 0.8) };
        p.Kps["left_wrist"] = (wristX / w, wristY / h, 0.9);
        p.Kps["left_elbow"] = (elbowX / w, elbowY / h, 0.9);
        return p;
    }

    [Fact]
    public void Rescue_small_square_phone_on_wrist_becomes_watch()
    {
        var person = Person(400, 500, 400, 650);
        var onWrist = new ScoredBox(380, 480, 420, 524, 0.4f);   // 40×44 at the wrist
        var bigPhone = new ScoredBox(600, 200, 700, 380, 0.8f);  // a real phone elsewhere
        var (mobiles, watches) = SgGeometry.RescueWristSmartwatches(
            new List<ScoredBox> { onWrist, bigPhone }, new List<ScoredBox>(), new[] { person }, 1280, 720);
        Assert.Single(mobiles);
        Assert.Equal(bigPhone, mobiles[0]);
        Assert.Single(watches);
        Assert.Equal(onWrist, watches[0]);
    }

    [Fact]
    public void Rescue_tall_phone_in_hand_stays_a_phone()
    {
        var person = Person(400, 500, 400, 650);
        var tall = new ScoredBox(385, 450, 415, 550, 0.6f);      // aspect 3.3 → not a watch
        var (mobiles, watches) = SgGeometry.RescueWristSmartwatches(
            new List<ScoredBox> { tall }, new List<ScoredBox>(), new[] { person }, 1280, 720);
        Assert.Single(mobiles);
        Assert.Empty(watches);
    }

    [Fact]
    public void PrimaryPerson_is_nearest_to_P01_face_else_largest()
    {
        var a = new PosePerson { Bbox = new Xywhn(0.2, 0.5, 0.2, 0.5) };
        a.Kps["nose"] = (0.2, 0.3, 0.9);
        var b = new PosePerson { Bbox = new Xywhn(0.7, 0.5, 0.4, 0.8) };
        b.Kps["nose"] = (0.7, 0.3, 0.9);
        var nearA = new ScoredBox(240, 180, 280, 250, 0.9f);     // around a's nose (256, 216)
        Assert.Same(a, SgGeometry.FindPrimaryPerson(new[] { a, b }, nearA, 1280, 720));
        Assert.Same(b, SgGeometry.FindPrimaryPerson(new[] { a, b }, null, 1280, 720)); // largest
    }

    [Fact]
    public void ModelSet_uses_v31_flat_names()
    {
        var set = SgModelSet.FromDir(Path.Combine(Path.GetTempPath(), "sg_names"));
        Assert.EndsWith("detector_model.onnx", set.Stage1);
        Assert.EndsWith("mouse_model.onnx", set.Mouse);
        Assert.EndsWith("fusion_config.json", set.Stage3Config);
        Assert.Contains("mouse_model.onnx", SgModelSet.FileNames);
        Assert.DoesNotContain("yolo11x.onnx", SgModelSet.FileNames);
    }

    [Fact]
    public void ModelSet_faces_use_the_face_lock_models_not_yunet_sface()
    {
        var set = SgModelSet.FromDir(Path.Combine(Path.GetTempPath(), "sg_names"));
        Assert.EndsWith("det_10g.onnx", set.FaceDet);
        Assert.EndsWith("w600k_r50.onnx", set.FaceRec);
        Assert.DoesNotContain("yunet.onnx", SgModelSet.FileNames);
        Assert.DoesNotContain("sface_model.onnx", SgModelSet.FileNames);
        // Old copies are removed from the PC cache.
        Assert.Contains("yunet.onnx", SgModelSet.StaleFileNames);
        Assert.Contains("sface_model.onnx", SgModelSet.StaleFileNames);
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
