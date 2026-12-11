using AlphaAITracker.Service;
using client.Services.Security;
using Xunit;

namespace client.Tests;

/// <summary>Runtime Policies "Block screenshots &amp; screen recording": which keys are swallowed, and when the service blocks.</summary>
public class ScreenCaptureBlockTests
{
    private const int PrtScn = 0x2C;

    [Theory]
    [InlineData(PrtScn, false, false, false, true)]   // Print Screen
    [InlineData(PrtScn, true, false, false, true)]    // Win+PrtScn (saves to Screenshots)
    [InlineData(PrtScn, false, false, true, true)]    // Alt+PrtScn (active window)
    [InlineData('S', true, true, false, true)]        // Win+Shift+S (Snipping Tool)
    [InlineData('R', true, true, false, true)]        // Win+Shift+R (Snipping Tool video)
    [InlineData('G', true, false, false, true)]       // Win+G (Game Bar)
    [InlineData('R', true, false, true, true)]        // Win+Alt+R (Game Bar record)
    [InlineData('S', false, true, false, false)]      // Shift+S = typing a capital S
    [InlineData('S', true, false, false, false)]      // Win+S = Search
    [InlineData('R', true, false, false, false)]      // Win+R = Run
    [InlineData('G', false, false, false, false)]     // typing g
    [InlineData('E', true, false, false, false)]      // Win+E = File Explorer
    public void ShouldBlock_only_the_capture_keys(int vk, bool win, bool shift, bool alt, bool blocked) =>
        Assert.Equal(blocked, ScreenCaptureKeyBlocker.ShouldBlock(vk, win, shift, alt));

    [Theory]
    [InlineData(true, true, false, false, true)]
    [InlineData(false, true, false, false, false)]  // ALPHA_DLP_ENABLED=false on the PC
    [InlineData(true, false, false, false, false)]  // switch off / not published
    [InlineData(true, true, true, false, false)]    // administrator at the PC or restrictions removed
    [InlineData(true, true, false, true, false)]    // tracker being removed
    public void Service_blocks_only_when_on_and_a_standard_user_is_at_the_PC(bool dlp, bool web, bool pause, bool removing, bool want) =>
        Assert.Equal(want, ScreenCaptureBlockWorker.Want(dlp, web, pause, removing));

    [Fact]
    public void Capture_programs_are_known_by_process_name()
    {
        Assert.Contains("SnippingTool", ScreenCaptureBlockWorker.CaptureProcesses);
        Assert.Contains("obs64", ScreenCaptureBlockWorker.CaptureProcesses);
        Assert.DoesNotContain("explorer", ScreenCaptureBlockWorker.CaptureProcesses);
        Assert.DoesNotContain("msedge", ScreenCaptureBlockWorker.CaptureProcesses);
    }
}
