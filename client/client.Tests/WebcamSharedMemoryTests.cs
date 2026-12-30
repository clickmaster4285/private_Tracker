using System.Runtime.InteropServices;
using client.Configuration;
using client.Core;
using client.Services;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using Xunit;

namespace client.Tests;

[Collection("webcam-shared-memory")]
public class WebcamSharedMemoryTests
{
    private static bool Write(WebcamSharedMemoryWriter writer, int w, int h, int stride, byte[] bytes)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { return writer.WriteFrame(w, h, handle.AddrOfPinnedObject(), stride, isBgra: false); }
        finally { handle.Free(); }
    }

    private static byte[] Pattern(int len, int seed)
    {
        var b = new byte[len];
        for (var i = 0; i < len; i++) b[i] = (byte)((i * 7 + seed) % 256);
        return b;
    }

    [Fact]
    public void SharedMemory_WriteAndRead_RoundtripSucceeds()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var writer = new WebcamSharedMemoryWriter();
        const int w = 4, h = 4;
        var src = Pattern(w * h * 3, 1);
        Assert.True(Write(writer, w, h, w * 3, src));
        Assert.True(WebcamSharedMemoryReader.IsProducerActive());

        using var reader = new WebcamSharedMemoryReader();
        Assert.True(reader.TryReadLatest(out var mat));
        using (mat)
        {
            Assert.Equal(w, mat!.Width);
            Assert.Equal(h, mat.Height);
            Assert.Equal(MatType.CV_8UC3, mat.Type());
            var dst = new byte[w * h * 3];
            Marshal.Copy(mat.Data, dst, 0, dst.Length);
            Assert.Equal(src, dst);
        }
    }

    [Fact]
    public void SharedMemory_NewestFrameWins_AcrossBothBuffers()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var writer = new WebcamSharedMemoryWriter();
        using var reader = new WebcamSharedMemoryReader();
        for (var n = 1; n <= 5; n++)
        {
            var size = 2 + n; // a different size every frame: size must belong to the same frame
            var src = Pattern(size * size * 3, n);
            Assert.True(Write(writer, size, size, size * 3, src));
            Assert.True(reader.TryReadLatest(out var mat));
            using (mat)
            {
                Assert.Equal(size, mat!.Width);
                var dst = new byte[size * size * 3];
                Marshal.Copy(mat.Data, dst, 0, dst.Length);
                Assert.Equal(src, dst);
            }
        }
    }

    [Fact]
    public void SharedMemory_PaddedRows_AreCopiedRowByRow()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var writer = new WebcamSharedMemoryWriter();
        const int w = 3, h = 2, stride = 16; // 9 bytes of pixels + 7 padding per row
        var src = Pattern(stride * h, 3);
        Assert.True(Write(writer, w, h, stride, src));

        using var reader = new WebcamSharedMemoryReader();
        Assert.True(reader.TryReadLatest(out var mat));
        using (mat)
        {
            for (var y = 0; y < h; y++)
            {
                var row = new byte[w * 3];
                Marshal.Copy(mat!.Data + y * (int)mat.Step(), row, 0, row.Length);
                Assert.Equal(src.Skip(y * stride).Take(w * 3).ToArray(), row);
            }
        }
    }

    [Fact]
    public void SharedMemory_ReaderStartedBeforeProducer_StillConnects()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Face check starts first (no mapping yet) — must not stay dead.
        using var reader = new WebcamSharedMemoryReader();
        Assert.False(reader.TryReadLatest(out _));

        using var writer = new WebcamSharedMemoryWriter();
        Assert.True(Write(writer, 2, 2, 6, Pattern(12, 5)));
        Assert.True(reader.TryReadLatest(out var mat));
        mat!.Dispose();
    }

    [Fact]
    public void SharedMemory_DisposedWriter_ReportsInactive()
    {
        if (!OperatingSystem.IsWindows()) return;

        var writer = new WebcamSharedMemoryWriter();
        Assert.False(WebcamSharedMemoryReader.IsProducerActive()); // no frame yet
        Assert.True(Write(writer, 2, 2, 6, Pattern(12, 1)));
        Assert.True(WebcamSharedMemoryReader.IsProducerActive());
        writer.Dispose();
        Assert.False(WebcamSharedMemoryReader.IsProducerActive());
    }

    [Fact]
    public void FaceCameraHandoff_RequestAndClear()
    {
        FaceCameraHandoff.Clear();
        Assert.False(FaceCameraHandoff.IsRequested);
        FaceCameraHandoff.Request();
        Assert.True(FaceCameraHandoff.IsRequested);
        FaceCameraHandoff.Clear();
        Assert.False(FaceCameraHandoff.IsRequested);
    }

    [Fact]
    public void ScreenCaptureService_WebcamMonitorOffline_ReturnsFallbackFrame()
    {
        if (!OperatingSystem.IsWindows()) return;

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

        var webcam = service.GetMonitors().FirstOrDefault(m => m.Name == "Webcam");
        Assert.NotNull(webcam);

        var frame = service.CaptureFrame(webcam.Index, 640);
        Assert.NotNull(frame);
        Assert.True(frame.Width > 0);
        Assert.True(frame.Height > 0);
        Assert.NotEmpty(frame.Bgra);
    }
}
