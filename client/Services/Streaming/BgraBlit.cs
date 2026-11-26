namespace client.Services.Streaming;

/// <summary>
/// Fast CPU blit and scale for BGRA buffers without GDI+ overhead.
/// </summary>
public static unsafe class BgraBlit
{
    public static void Draw(
        byte* src, int sw, int sh, int srcStride,
        byte* dst, int dstStride,
        int destX, int destY, int destW, int destH,
        int threads = 1)
    {
        if (sw <= 0 || sh <= 0 || destW <= 0 || destH <= 0 || src == null || dst == null)
            return;

        int numThreads = Math.Max(1, threads);
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = numThreads };

        Parallel.For(0, destH, parallelOptions, y =>
        {
            int sy = (int)((long)y * sh / destH);
            if (sy >= sh) sy = sh - 1;
            byte* srcRow = src + (sy * srcStride);
            byte* dstRow = dst + ((destY + y) * dstStride) + (destX * 4);

            if (sw == destW)
            {
                for (int x = 0; x < destW; x++)
                {
                    int so = x * 4;
                    int dof = x * 4;
                    dstRow[dof + 0] = srcRow[so + 0];
                    dstRow[dof + 1] = srcRow[so + 1];
                    dstRow[dof + 2] = srcRow[so + 2];
                    dstRow[dof + 3] = 255;
                }
            }
            else
            {
                for (int x = 0; x < destW; x++)
                {
                    int sx = (int)((long)x * sw / destW);
                    if (sx >= sw) sx = sw - 1;
                    int so = sx * 4;
                    int dof = x * 4;
                    dstRow[dof + 0] = srcRow[so + 0];
                    dstRow[dof + 1] = srcRow[so + 1];
                    dstRow[dof + 2] = srcRow[so + 2];
                    dstRow[dof + 3] = 255;
                }
            }
        });
    }
}
