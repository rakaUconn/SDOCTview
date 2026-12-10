using SdOct.Core.Processing;
using SdOct.Core.Spectrum;

namespace SdOct.Core.Gpu;

/// <summary>Dispersion phase  psi(x) = A2 x^2 + A3 x^3,  x = (sample - Center) / HalfWidth  over the k-linear samples (radians at |x| = 1).</summary>
public readonly record struct DispersionParameters(double A2, double A3, double Center, double HalfWidth)
{
    public static DispersionParameters None(int n) => new(0, 0, n / 2.0, n / 2.0);
}

/// <summary>Sharpness: sum(I^2)/sum(I)^2 over the depth range (whole-image, favours one dominant reflector). PeakHeight: mean over the A-lines of the largest amplitude in the range (a phase-only correction keeps the energy, so a higher peak is a narrower peak; robust for a layer such as a tape surface).</summary>
public enum DispersionMetric { Sharpness, PeakHeight }

public sealed class DispersionResult
{
    public DispersionParameters Parameters;
    public double SharpnessBefore, SharpnessAfter;
    public double PeakWidthBefore, PeakWidthAfter;     // -6 dB width of the mean A-scan in depth bins
    public int Evaluations;
    public int LitStart, LitEnd;
}

/// <summary>
/// Numerical dispersion compensation: estimates the quadratic and cubic dispersion phase that makes the A-scan sharpest
/// (grid search with refinement on a subset of A-lines, evaluated on the GPU - the same idea as the plugin of OCTproZ).
/// Best done with a mirror or any strong, thin reflector in the beam.
/// </summary>
public static class DispersionEstimator
{
    /// <summary>
    /// k-linear sample range that holds the lit pixels: centre and half width, from the calibration in use.
    /// </summary>
    public static DispersionParameters Geometry(int n, int litLo, int litHi, double[]? pixelMap, double[]? spectrum)
    {
        double j0 = 0, j1 = n - 1;
        if (pixelMap is { Length: > 0 })
        {
            int a = 0; while (a < n - 1 && pixelMap[a] < litLo) a++;
            int b = n - 1; while (b > 0 && pixelMap[b] > litHi) b--;
            j0 = a; j1 = Math.Max(b, a + 1);
        }
        else if (spectrum is { Length: > 0 } && spectrum.Length >= n)
        {
            // OCTLib / GPU: sample j has wavenumber 1/spectrum[0] - j * step
            double k0 = 1 / spectrum[0], step = (k0 - 1 / spectrum[n - 1]) / (n - 1);
            double J(double lambda) => (k0 - 1 / lambda) / step;
            j0 = Math.Clamp(J(spectrum[Math.Clamp(litLo, 0, n - 1)]), 0, n - 1);
            j1 = Math.Clamp(J(spectrum[Math.Clamp(litHi - 1, 0, n - 1)]), 0, n - 1);
        }
        else { j0 = litLo; j1 = litHi - 1; }
        if (j1 - j0 < 8) { j0 = 0; j1 = n - 1; }
        return new DispersionParameters(0, 0, (j0 + j1) / 2, (j1 - j0) / 2);
    }

    /// <summary>Sharpness of a set of A-lines: mean of  sum(I^2) / sum(I)^2  over the depth bins (higher = narrower peaks).</summary>
    static double Sharpness(float[] linear, int lines, int depth, int d0, int d1)
    {
        d1 = Math.Min(d1, depth);
        double acc = 0;
        for (int j = 0; j < lines; j++)
        {
            double s1 = 0, s2 = 0;
            for (int d = d0; d < d1; d++) { double v = linear[j * depth + d]; s1 += v; s2 += v * v; }
            acc += s1 > 0 ? s2 / (s1 * s1) : 0;
        }
        return acc / lines;
    }

    static double PeakHeight(float[] linear, int lines, int depth, int d0, int d1)
    {
        d1 = Math.Min(d1, depth);
        double acc = 0;
        for (int j = 0; j < lines; j++)
        {
            float mx = 0;
            for (int d = d0; d < d1; d++) mx = Math.Max(mx, linear[j * depth + d]);
            acc += mx;
        }
        return acc / lines;
    }

    static double PeakWidth(float[] linear, int lines, int depth, int d0, int d1)
    {
        d1 = Math.Min(d1, depth);
        var mean = new double[depth];
        for (int j = 0; j < lines; j++) for (int d = 0; d < depth; d++) mean[d] += linear[j * depth + d];
        int p = d0; for (int d = d0; d < d1; d++) if (mean[d] > mean[p]) p = d;
        double half = mean[p] / 2; int l = p, r = p;
        while (l > 0 && mean[l] > half) l--;
        while (r < depth - 1 && mean[r] > half) r++;
        return r - l;
    }

    /// <param name="frame">U8 frame, alines x n.</param>
    /// <param name="configure">sets calibration (spectrum / pixel map) and background on the helper reconstructor; dispersion is set here.</param>
    /// <param name="geometry">centre / half width of the lit k range (see <see cref="Geometry"/>).</param>
    public static DispersionResult Estimate(byte[] frame, int alines, int n, Action<GpuReconstructor> configure,
        DispersionParameters geometry, int minDepthBin = 12, int maxLines = 64, CancellationToken ct = default,
        int maxDepthBin = int.MaxValue, double a2Range = 60, double a3Range = 30, DispersionMetric metric = DispersionMetric.Sharpness)
    {
        int m = Math.Min(maxLines, alines);
        var sub = new byte[m * n];
        for (int j = 0; j < m; j++) Array.Copy(frame, (long)(j * (double)alines / m) * n, sub, j * n, n);
        using var g = new GpuReconstructor(n, m);
        configure(g);
        int depth = n / 2;
        var inten = new float[m * depth];
        int evals = 0;
        double Eval(double a2, double a3, out double width)
        {
            ct.ThrowIfCancellationRequested();
            g.SetDispersion(a2 != 0 || a3 != 0, (float)a2, (float)a3, (float)geometry.Center, (float)geometry.HalfWidth);
            g.Process(sub, inten);
            evals++;
            width = PeakWidth(inten, m, depth, minDepthBin, maxDepthBin);
            return metric == DispersionMetric.PeakHeight ? PeakHeight(inten, m, depth, minDepthBin, maxDepthBin) : Sharpness(inten, m, depth, minDepthBin, maxDepthBin);
        }

        double s0 = Eval(0, 0, out double w0);
        double bestS = s0, bestA2 = 0, bestA3 = 0, bestW = w0;
        // coarse grid, then two refinements around the best point
        double r2 = a2Range, r3 = a3Range, st2 = a2Range / 10, st3 = a3Range / 5;
        for (int round = 0; round < 3; round++)
        {
            double c2 = bestA2, c3 = bestA3;
            int n2 = round == 0 ? (int)(r2 / st2) : 2, n3 = round == 0 ? (int)(r3 / st3) : 2;
            for (int i = -n2; i <= n2; i++)
                for (int k = -n3; k <= n3; k++)
                {
                    double a2 = round == 0 ? i * st2 : c2 + i * st2, a3 = round == 0 ? k * st3 : c3 + k * st3;
                    double s = Eval(a2, a3, out double w);
                    if (s > bestS) { bestS = s; bestA2 = a2; bestA3 = a3; bestW = w; }
                }
            st2 /= 3; st3 /= 3;
        }
        return new DispersionResult
        {
            Parameters = new DispersionParameters(bestA2, bestA3, geometry.Center, geometry.HalfWidth),
            SharpnessBefore = s0, SharpnessAfter = bestS, PeakWidthBefore = w0, PeakWidthAfter = bestW, Evaluations = evals,
        };
    }

    /// <summary>
    /// Depth-gated estimate for a layer in a scene with stronger reflections elsewhere (tape on a window, tissue below a cover glass, ...):
    /// the A-scan without compensation is cut to the depth bins [gateStart, gateEnd), transformed back to the analytic k-domain signal, and only this
    /// layer's fringe is used for the search. The strong reflections outside the gate no longer leak into the metric when the trial phase chirps them.
    /// The metric is the mean over the A-lines of the largest depth amplitude (phase-only correction keeps the energy, so higher = narrower).
    /// </summary>
    public static DispersionResult EstimateGated(byte[] frame, int alines, int n, Action<GpuReconstructor> configure, DispersionParameters geometry,
        int gateStart, int gateEnd, int maxLines = 32, double a2Range = 60, double a3Range = 30, CancellationToken ct = default)
    {
        int m = Math.Min(maxLines, alines);
        var sub = new byte[m * n];
        for (int j = 0; j < m; j++) Array.Copy(frame, (long)(j * (double)alines / m) * n, sub, j * n, n);
        int depth = n / 2;
        var re = new float[m * depth]; var im = new float[m * depth];
        using (var g = new GpuReconstructor(n, m))
        {
            configure(g);
            g.SetDispersion(false, 0, 0, (float)geometry.Center, (float)geometry.HalfWidth);
            g.Process(sub, null, null, re, im);
        }
        gateStart = Math.Clamp(gateStart, 1, depth - 2); gateEnd = Math.Clamp(gateEnd, gateStart + 2, depth);
        // analytic k-domain signal of the gated layer, one row per A-line
        var ana = new System.Numerics.Complex[m][];
        Parallel.For(0, m, j =>
        {
            var spec = new System.Numerics.Complex[n];
            for (int d = gateStart; d < gateEnd; d++) spec[d] = new System.Numerics.Complex(re[j * depth + d], im[j * depth + d]);
            ana[j] = ComplexFft.Inverse(spec);
        });
        int evals = 0;
        double Eval(double a2, double a3, out double width)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref evals);
            var peaks = new double[m]; var widths = new double[m];
            Parallel.For(0, m, j =>
            {
                var z = new System.Numerics.Complex[n];
                for (int i = 0; i < n; i++)
                {
                    double x = Math.Clamp((i - geometry.Center) / geometry.HalfWidth, -1, 1), psi = a2 * x * x + a3 * x * x * x;
                    z[i] = ana[j][i] * new System.Numerics.Complex(Math.Cos(-psi), Math.Sin(-psi));
                }
                var y = ComplexFft.Forward(z);
                double mx = 0; int p = 0;
                for (int d = 1; d < depth; d++) { double v = y[d].Magnitude; if (v > mx) { mx = v; p = d; } }
                int l = p, r = p; while (l > 0 && y[l].Magnitude > mx / 2) l--; while (r < depth - 1 && y[r].Magnitude > mx / 2) r++;
                peaks[j] = mx; widths[j] = r - l;
            });
            width = widths.Average();
            return peaks.Average();
        }

        double s0 = Eval(0, 0, out double w0);
        double bestS = s0, bestA2 = 0, bestA3 = 0, bestW = w0;
        double st2 = a2Range / 10, st3 = a3Range / 5;
        for (int round = 0; round < 3; round++)
        {
            double c2 = bestA2, c3 = bestA3;
            int n2 = round == 0 ? (int)Math.Round(a2Range / st2) : 2, n3 = round == 0 ? (int)Math.Round(a3Range / st3) : 2;
            for (int i = -n2; i <= n2; i++)
                for (int k = -n3; k <= n3; k++)
                {
                    double a2 = round == 0 ? i * st2 : c2 + i * st2, a3 = round == 0 ? k * st3 : c3 + k * st3;
                    double sc = Eval(a2, a3, out double w);
                    if (sc > bestS) { bestS = sc; bestA2 = a2; bestA3 = a3; bestW = w; }
                }
            st2 /= 3; st3 /= 3;
        }
        return new DispersionResult
        {
            Parameters = new DispersionParameters(bestA2, bestA3, geometry.Center, geometry.HalfWidth),
            SharpnessBefore = s0, SharpnessAfter = bestS, PeakWidthBefore = w0, PeakWidthAfter = bestW, Evaluations = evals,
        };
    }
}
