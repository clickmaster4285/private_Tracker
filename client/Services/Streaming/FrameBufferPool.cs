using System.Collections.Concurrent;

namespace client.Services.Streaming;

/// <summary>
/// Reusable byte buffer pool for video stream frames.
/// Holds released buffers of the current frame size to avoid GC churn during live streaming.
/// </summary>
public sealed class FrameBufferPool
{
    private readonly ConcurrentStack<byte[]> _stack = new();
    private int _currentSize;

    public byte[] Rent(int size)
    {
        if (_currentSize != size)
        {
            _stack.Clear();
            _currentSize = size;
        }

        if (_stack.TryPop(out var buf) && buf.Length == size)
            return buf;

        return new byte[size];
    }

    public void Return(byte[] buffer)
    {
        if (buffer.Length == _currentSize)
            _stack.Push(buffer);
    }
}
