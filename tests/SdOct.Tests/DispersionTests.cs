using SdOct.Core.Gpu;
using Xunit;
using Xunit.Abstractions;

namespace SdOct.Tests;

public class DispersionTests
{
    readonly ITestOutputHelper _out;
    public DispersionTests(ITestOutputHelper o) => _out = o;

    // k-linear fringe of a mirror with a known dispersion phase over a band occupying the middle of the sweep
    static byte[] Dispersed(int alines, int n, double a2, double a3, double center, double half, double cycles)
    {
        var rnd = new Random(2);
        var f = new byte[alines * n];
        for (int a = 0; a < alines; a++)
            for (int j = 0; j < n; j++)
            {
                double x = (j - center) / half;
                double env = Math.Abs(x) <= 1 ? 0.5 + 0.5 * Math.Cos(Math.PI * x / 2 * 1.0) * 0 + 0.5 * Math.Cos(Math.PI * x / 2) : 0;
                double phase = 2 * Math.PI * cycles * j / n + a2 * x * x + a3 * x * x * x;
                f[a * n + j] = (byte)Math.Clamp(100 * env + 80 * env * Math.Cos(phase) + rnd.Next(-1, 2), 0, 255);
            }
        return f;
    }

    [Fact]
    public void Estimator_RecoversDispersion_AndSharpensThePeak()
    {
        if (!GpuReconstructor.IsAvailable) return;
        const int n = 2048, Y = 40; const double center = 1100, half = 450;
        var frame = Dispersed(Y, n, 30, -10, center, half, 220);
        var geo = new DispersionParameters(0, 0, center, half);
        var r = DispersionEstimator.Estimate(frame, Y, n, g => g.SetCalibration(null, true, false), geo);
        _out.WriteLine($"a2 {r.Parameters.A2:F1}, a3 {r.Parameters.A3:F1}; sharpness {r.SharpnessBefore:E3} -> {r.SharpnessAfter:E3}; width {r.PeakWidthBefore} -> {r.PeakWidthAfter} bins; {r.Evaluations} evaluations");
        Assert.True(r.SharpnessAfter > 1.5 * r.SharpnessBefore);
        Assert.InRange(Math.Abs(r.Parameters.A2), 20, 40);     // true 30 (sign depends on the transform convention)
        Assert.True(r.PeakWidthAfter < r.PeakWidthBefore);
    }

    [Fact]
    public void GatedEstimator_IgnoresAStrongerReflectorElsewhere()
    {
        if (!GpuReconstructor.IsAvailable) return;
        const int n = 2048, Y = 40; const double center = 1100, half = 450;
        var layer = Dispersed(Y, n, 30, -10, center, half, 220);
        var strong = Dispersed(Y, n, 0, 0, center, half, 70);
        var frame = new byte[Y * n];
        for (int i = 0; i < frame.Length; i++)           // weak dispersed layer + a stronger undispersed reflector (offset removed once)
            frame[i] = (byte)Math.Clamp(layer[i] * 0.45 + strong[i] * 0.55, 0, 255);
        var geo = new DispersionParameters(0, 0, center, half);
        var r = DispersionEstimator.EstimateGated(frame, Y, n, g => g.SetCalibration(null, true, false), geo, 190, 250);
        _out.WriteLine($"gated: a2 {r.Parameters.A2:F1}, a3 {r.Parameters.A3:F1}; peak x{r.SharpnessAfter / r.SharpnessBefore:F2}; width {r.PeakWidthBefore} -> {r.PeakWidthAfter}");
        Assert.InRange(Math.Abs(r.Parameters.A2), 20, 40);
        Assert.True(r.SharpnessAfter > 1.3 * r.SharpnessBefore);
    }

    [Fact]
    public void Dispersion_Off_IsIdenticalToPlainReconstruction()
    {
        if (!GpuReconstructor.IsAvailable) return;
        const int n = 2048, Y = 8;
        var frame = Dispersed(Y, n, 0, 0, 1100, 450, 150);
        using var g = new GpuReconstructor(n, Y);
        g.SetCalibration(null, true, true);
        var plain = new float[Y * 1024]; g.Process(frame, plain);
        g.SetDispersion(true, 0f, 0f, 1100, 450);                       // enabled but zero phase: the analytic round trip must not change anything
        var withZero = new float[Y * 1024]; g.Process(frame, withZero);
        double max = 0; for (int i = 0; i < plain.Length; i++) if (i % 1024 > 2 && plain[i] > -80) max = Math.Max(max, Math.Abs(plain[i] - withZero[i]));
        _out.WriteLine($"max |diff| with zero dispersion phase: {max:F4} dB");
        Assert.True(max < 0.05);
    }
}
