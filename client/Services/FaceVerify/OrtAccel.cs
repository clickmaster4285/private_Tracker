using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace client.Services.FaceVerify;

/// <summary>
/// Where an ONNX model runs: NPU (Intel AI Boost / AMD / Qualcomm, through DirectML
/// <c>device_filter=npu</c>), graphics card (DirectML adapter index) or CPU.
/// </summary>
public static class OrtAccel
{
    /// <summary>
    /// DirectML session options. <paramref name="npu"/> = run on the NPU (DirectML picks it through
    /// DXCore; the graphics-card index is ignored). <paramref name="strict"/> = every operator must run
    /// on that device (no silent CPU fallback), so a session that loads really runs there.
    /// </summary>
    public static SessionOptions DirectMlOptions(int gpuIndex, bool npu, bool strict)
    {
        var o = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, // required by DirectML
            EnableMemoryPattern = false,                  // required by DirectML
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        try
        {
            if (strict) o.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
            if (npu)
                o.AppendExecutionProvider("DML", new Dictionary<string, string>
                {
                    ["device_filter"] = "npu",
                    ["performance_preference"] = "high_performance",
                });
            else
                o.AppendExecutionProvider_DML(gpuIndex);
            return o;
        }
        catch
        {
            o.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens <paramref name="modelPath"/> on the best graphics card DirectML can use (NVIDIA → AMD →
    /// Intel Arc / built-in), checked with one test run; any failure falls back to the CPU with
    /// <paramref name="cpuOptions"/>. A few small shape operators may still run on the CPU (allowed),
    /// the heavy layers run on the card. <c>ALPHA_FACE_GPU=false</c> = always CPU.
    /// </summary>
    public static InferenceSession CreateSession(string modelPath, SessionOptions cpuOptions, out string device)
    {
        var off = string.Equals(Environment.GetEnvironmentVariable("ALPHA_FACE_GPU"), "false", StringComparison.OrdinalIgnoreCase)
               || string.Equals(Environment.GetEnvironmentVariable("ALPHA_SCREENGUARD_GPU"), "false", StringComparison.OrdinalIgnoreCase);
        if (!off && OperatingSystem.IsWindows())
        {
            foreach (var gpu in client.Services.ScreenGuard.SgGpu.Candidates())
            {
                SessionOptions? o = null;
                InferenceSession? s = null;
                try
                {
                    o = DirectMlOptions(gpu.Index, npu: false, strict: false);
                    s = new InferenceSession(modelPath, o);
                    using (s.Run(DummyInputs(s))) { } // proves the card really runs it (and warms it up)
                    device = $"GPU: {gpu.Name}";
                    var keep = s;
                    s = null;
                    return keep;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[accel] {Path.GetFileName(modelPath)} cannot run on {gpu.Name}: {ex.Message}");
                }
                finally
                {
                    s?.Dispose();
                    o?.Dispose(); // the session keeps its own copy of the options
                }
            }
        }
        device = "CPU";
        return new InferenceSession(modelPath, cpuOptions);
    }

    /// <summary>Zero-filled float inputs for every model input (free dims: batch 1, others 640).</summary>
    public static List<NamedOnnxValue> DummyInputs(InferenceSession s)
    {
        var list = new List<NamedOnnxValue>();
        foreach (var (name, meta) in s.InputMetadata)
        {
            var dims = meta.Dimensions.Select((d, k) => d > 0 ? d : k == 0 ? 1 : 640).ToArray();
            list.Add(NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(dims)));
        }
        return list;
    }
}
