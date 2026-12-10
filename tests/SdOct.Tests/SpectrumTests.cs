using SdOct.Core.Spectrum;
using Xunit;

namespace SdOct.Tests;

public class SpectrumTests
{
    // truth: a mildly non-linear spectrometer 720..890 nm
    static double TrueLambda(int i) { double t = i / 2047.0; return 720 + 170 * (t + 0.04 * Math.Sin(Math.PI * t)) / 1.0; }

    static byte[] MirrorFringe(int alines, int n, double zUm, Random rnd)
    {
        var f = new byte[alines * n];
        for (int j = 0; j < alines; j++)
            for (int i = 0; i < n; i++)
            {
                double k = 2 * Math.PI / (TrueLambda(i) / 1000.0);
                double v = 128 + 90 * Math.Cos(2 * k * zUm) + rnd.Next(-2, 3);
                f[j * n + i] = (byte)Math.Clamp(v, 0, 255);
            }
        return f;
    }

    [Fact]
    public void Fft_RoundTrip_PowerOfTwoAndBluestein()
    {
        foreach (int n in new[] { 64, 100 })
        {
            var x = Enumerable.Range(0, n).Select(i => new System.Numerics.Complex(Math.Sin(i * 0.3), Math.Cos(i * 0.1))).ToArray();
            var y = ComplexFft.Inverse(ComplexFft.Forward(x));
            for (int i = 0; i < n; i++) Assert.True((x[i] - y[i]).Magnitude < 1e-9);
        }
    }

    [Fact]
    public void Filter_HasTenBinGap()
    {
        var f = SpectrumCalibrator.BuildFilter(2048, 10);
        Assert.Equal(0, f[1023].Real); Assert.Equal(1, f[1024].Real); Assert.Equal(1, f[2037].Real); Assert.Equal(0, f[2038].Real);
        Assert.Equal(1014, f.Count(c => c.Real == 1));
    }

    [Fact]
    public void Calibrator_RecoversSpectrometerWavelengths()
    {
        const int n = 2048;
        var frame = MirrorFringe(40, n, 226, new Random(3));
        var s = new SpectrumSettings { StartWavelengthNm = TrueLambda(0), EndWavelengthNm = TrueLambda(n - 1), PolynomialOrder = 3 };
        var r = SpectrumCalibrator.Analyze(frame, 40, n, s);
        Assert.Equal(n, r.FullFitted.Length);
        Assert.Equal(n, r.StepWise.Length);
        double sq = 0; int cnt = 0;
        for (int i = 150; i < n - 150; i++) { double e = r.FullFitted[i] - TrueLambda(i); sq += e * e; cnt++; }
        double rms = Math.Sqrt(sq / cnt);
        Assert.True(rms < 1.5, $"rms error {rms:F2} nm");
        Assert.True(r.PhaseSd.All(double.IsFinite));
        Assert.True(r.PhaseSd.Max() < 1.3 * r.PhaseSd.Min());   // every A-line shows the same (non-linear spectrometer) residual
    }

    [Fact]
    public void PolynomialFit_RecoversCoefficients()
    {
        var x = Enumerable.Range(0, 100).Select(i => 500.0 + i * 3).ToArray();
        var y = x.Select(v => 2 + 0.01 * v - 3e-6 * v * v).ToArray();
        var c = SpectrumCalibrator.PolynomialFit(x, y, 2);
        Assert.Equal(2, c[0], 3); Assert.Equal(0.01, c[1], 6); Assert.Equal(-3e-6, c[2], 9);
    }

    [Fact]
    public void Calibrator_PartiallyLitSensor_RecoversCurvature()
    {
        // light only on pixels 600..1100 (a narrow source band), wavelengths 625..775 nm across the lit range with curvature c1 = -25 nm
        const int n = 2048, lo = 600, hi = 1100, alines = 60;
        var rnd = new Random(11);
        var f = new byte[alines * n];
        double Lam(int i) { double u = (i - lo) / (double)(hi - lo - 1); return SpectrumCalibrator.ModelWavelength(u, 625, 775, new[] { -25.0 }); }
        for (int j = 0; j < alines; j++)
        {
            double ph = rnd.NextDouble() * 6;                       // random fringe phase per A-line (vibration)
            for (int i = lo; i < hi; i++)
            {
                double env = 0.5 - 0.5 * Math.Cos(2 * Math.PI * (i - lo) / (hi - lo));   // spectral shape (0 at the ends)
                double v = 60 * env + 40 * env * Math.Cos(2 * (2 * Math.PI / (Lam(i) / 1000.0)) * 40 + ph) + rnd.Next(-1, 2);
                f[j * n + i] = (byte)Math.Clamp(v, 0, 255);
            }
        }
        var (a, b) = SpectrumCalibrator.DetectIlluminatedRange(f, alines, n, 0.1, 0);
        Assert.InRange(a, lo - 5, lo + 120); Assert.InRange(b, hi - 120, hi + 5);
        var r = SpectrumCalibrator.Analyze(f, alines, n, new SpectrumSettings { StartWavelengthNm = Lam(a), EndWavelengthNm = Lam(b - 1), StartIndex = a, EndIndex = b, PolynomialOrder = 2 });
        double sq = 0; for (int i = a + 20; i < b - 20; i++) { double e = r.FullFitted[i] - Lam(i); sq += e * e; }
        double rms = Math.Sqrt(sq / (b - a - 40));
        Assert.True(rms < 2.5, $"rms {rms:F2} nm");
        Assert.NotNull(r.ModelCoefficients);
    }
}
