using System.Reflection;
using client.Services.Streaming;
using Xunit;

namespace client.Tests;

/// <summary>The fast multi-core BGRA→I420 conversion must give standard BT.601 values.</summary>
public class ScreenVp8ColorTests
{
    private static byte[] Convert(int w, int h, byte[] bgra)
    {
        var enc = (ScreenVp8Encoder)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ScreenVp8Encoder));
        typeof(ScreenVp8Encoder).GetField("_threads", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(enc, 2);
        var m = typeof(ScreenVp8Encoder).GetMethod("BgraToI420", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (byte[])m.Invoke(enc, new object[] { w, h, bgra })!;
    }

    private static byte[] Fill(int w, int h, byte b, byte g, byte r)
    {
        var a = new byte[w * h * 4];
        for (var i = 0; i < a.Length; i += 4) { a[i] = b; a[i + 1] = g; a[i + 2] = r; a[i + 3] = 255; }
        return a;
    }

    [Theory]
    [InlineData(255, 255, 255, 235, 128, 128)] // white
    [InlineData(0, 0, 0, 16, 128, 128)]        // black
    [InlineData(0, 0, 255, 82, 90, 240)]       // red (B,G,R order)
    [InlineData(255, 0, 0, 41, 240, 110)]      // blue
    public void SolidColours(byte b, byte g, byte r, int y, int u, int v)
    {
        const int w = 6, h = 4; // even + chroma rows split across threads
        var i420 = Convert(w, h, Fill(w, h, b, g, r));
        Assert.Equal(w * h + 2 * 3 * 2, i420.Length);
        Assert.All(i420[..(w * h)], p => Assert.InRange(p, y - 1, y + 1));
        Assert.InRange(i420[w * h], u - 1, u + 1);
        Assert.InRange(i420[w * h + 6], v - 1, v + 1);
    }

    [Fact]
    public void OddSize_DoesNotOverrun()
    {
        var i420 = Convert(5, 3, Fill(5, 3, 10, 20, 30));
        Assert.Equal(15 + 2 * 3 * 2, i420.Length);
    }
}
