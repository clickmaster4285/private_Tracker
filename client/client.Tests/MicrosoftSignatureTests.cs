using System.Diagnostics;
using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

/// <summary>
/// The offline update worker runs a downloaded Defender definition package only when it carries
/// an intact Microsoft signature (checked without internet).
/// </summary>
public class MicrosoftSignatureTests
{
    private static string? DotnetExe()
    {
        var p = Process.GetCurrentProcess().MainModule?.FileName;
        if (p != null && Path.GetFileName(p).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)) return p;
        var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        return File.Exists(pf) ? pf : null;
    }

    [Fact]
    public void MicrosoftSignedFile_IsAccepted_ChangedCopyIsRefused()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dotnet = DotnetExe();
        if (dotnet == null) return; // no Microsoft-signed file to test with on this machine

        Assert.Equal(MicrosoftSignature.Verdict.Microsoft, MicrosoftSignature.Check(dotnet));

        var copy = Path.Combine(Path.GetTempPath(), "sigtest-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            var bytes = File.ReadAllBytes(dotnet);
            bytes[bytes.Length / 2] ^= 0xFF; // one byte changed after signing
            File.WriteAllBytes(copy, bytes);
            Assert.Equal(MicrosoftSignature.Verdict.Invalid, MicrosoftSignature.Check(copy));
        }
        finally
        {
            try { File.Delete(copy); } catch { /* temp */ }
        }
    }

    [Fact]
    public void UnsignedFile_IsNotMicrosoft()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), "sigtest-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllText(path, "not a program");
            Assert.NotEqual(MicrosoftSignature.Verdict.Microsoft, MicrosoftSignature.Check(path));
        }
        finally
        {
            try { File.Delete(path); } catch { /* temp */ }
        }
    }
}
