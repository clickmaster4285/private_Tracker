using client.Services;
using client.Services.Streaming;
using Xunit;

namespace client.Tests;

/// <summary>Pooled stream buffers and the fast BGRA copy / scale used by the live stream.</summary>
public unsafe class FastCaptureTests
{
    [Fact]
    public void Pool_ReusesOnlyReleasedBuffers_AndReleaseIsIdempotent()
    {
        var pool = new FrameBufferPool();
        var a = pool.Rent(64);
        var b = pool.Rent(64);
        Assert.NotSame(a, b); // a is still owned by its frame → never handed out twice

        var frame = new ScreenFrame { Bgra = a, Width = 4, Height = 4, Pool = pool };
        frame.Release();
        frame.Release(); // second call must not enqueue the same buffer again
        var c = pool.Rent(64);
        var d = pool.Rent(64);
        Assert.Same(a, c);
        Assert.NotSame(a, d);
    }

    [Fact]
    public void Pool_DropsBuffersOfAnOldSize()
    {
        var pool = new FrameBufferPool();
        var small = pool.Rent(16);
        pool.Return(small);
        var big = pool.Rent(32);
        Assert.Equal(32, big.Length);
        pool.Return(small); // wrong size now → ignored
        Assert.Equal(32, pool.Rent(32).Length);
    }

    [Fact]
    public void Draw_SameSize_CopiesPixelsAndSetsAlpha()
    {
        var src = new byte[3 * 2 * 4];
        for (var i = 0; i < src.Length; i++) src[i] = (byte)(i % 4 == 3 ? 0 : i);
        var dst = new byte[src.Length];
        fixed (byte* s = src) fixed (byte* d = dst)
            BgraBlit.Draw(s, 3, 2, 12, d, 12, 0, 0, 3, 2, 2);
        for (var i = 0; i < dst.Length; i++)
            Assert.Equal(i % 4 == 3 ? 255 : src[i], dst[i]);
    }

    [Fact]
    public void Draw_Scaled_SolidColourStaysSolid_AndRespectsOffset()
    {
        const int sw = 40, sh = 30, dw = 16, dh = 12, outW = 20, outH = 16;
        var src = new byte[sw * sh * 4];
        for (var i = 0; i < src.Length; i += 4) { src[i] = 10; src[i + 1] = 120; src[i + 2] = 200; }
        var dst = new byte[outW * outH * 4];
        fixed (byte* s = src) fixed (byte* d = dst)
            BgraBlit.Draw(s, sw, sh, sw * 4, d, outW * 4, 2, 3, dw, dh, 3);
        for (var y = 0; y < outH; y++)
        for (var x = 0; x < outW; x++)
        {
            var o = (y * outW + x) * 4;
            var inside = x >= 2 && x < 2 + dw && y >= 3 && y < 3 + dh;
            if (inside)
            {
                Assert.InRange(dst[o], 9, 11);
                Assert.InRange(dst[o + 1], 119, 121);
                Assert.InRange(dst[o + 2], 199, 201);
                Assert.Equal(255, dst[o + 3]);
            }
            else
                Assert.Equal(0, dst[o + 3]); // nothing written outside the target rectangle
        }
    }
}
