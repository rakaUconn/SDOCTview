using SdOct.Core.Gpu;
using SdOct.Core.Oct;
using SdOct.Core.Processing;
using Xunit;
using Xunit.Abstractions;

namespace SdOct.Tests;

public class GpuTests
{
    readonly ITestOutputHelper _out;
    public GpuTests(ITestOutputHelper o) => _out = o;

    static byte[] Frame(double[] spec, int y, int n)
    {
        var rnd = new Random(5);
        var f = new byte[y * n];
        for (int j = 0; j < y; j++)
            for (int i = 0; i < n; i++)
            {
                double k = 2 * Math.PI / (spec[i] / 1000.0);
                f[j * n + i] = (byte)Math.Clamp(120 + 60 * Math.Cos(2 * k * (100 + j * 0.2)) + 30 * Math.Cos(2 * k * 300) + rnd.Next(-3, 4), 0, 255);
            }
        return f;
    }

    [Fact]
    public void Gpu_MatchesOctLibCpu()
    {
        if (!GpuReconstructor.IsAvailable) { _out.WriteLine("no CUDA GPU - skipped"); return; }
        _out.WriteLine(GpuReconstructor.DeviceDescription());
        var spec = SpectrumFile.Read(Path.Combine(AppContext.BaseDirectory, "20211028_regular_spectrum_150.spectrum"));
        const int Y = 100, N = 2048;
        var frame = Frame(spec, Y, N);
        var bg = new byte[N]; for (int i = 0; i < N; i++) bg[i] = (byte)(100 + i % 7);

        // CPU reference (OCTLib) with background subtraction
        var i16 = new short[Y * N];
        BackgroundTools.ToInt16(frame, bg, N, Y, i16);
        var cpu = new OctEngine().Process(OctSystemType.Normal,
            new EngineSettings { AlineCount = Y, RawAlineSize = N, Spectrum = spec, Hanning = true, Decibel = true }, i16);

        using var gpu = new GpuReconstructor(N, Y);
        gpu.SetCalibration(spec, true, true);
        gpu.SetBackground(bg);
        var inten = new float[Y * 1024]; var phase = new float[Y * 1024]; var enf = new float[Y];
        gpu.Process(frame, inten, phase, enface: enf, projection: EnFaceProjection.Mean, depthStart: 50, depthEnd: 400);

        double sum = 0, max = 0; int cnt = 0;
        for (int j = 0; j < Y; j++)
            for (int d = 3; d < 1024; d++)
            {
                double e = Math.Abs(inten[j * 1024 + d] - cpu.Intensity[j * 1024 + d]);
                sum += e; cnt++; if (e > max) max = e;
            }
        _out.WriteLine($"mean |diff| = {sum / cnt:F5} dB, max = {max:F3} dB");
        Assert.True(sum / cnt < 0.02, $"mean diff {sum / cnt}");
        // en-face = mean of dB over [50,400)
        double m = 0; for (int d = 50; d < 400; d++) m += cpu.Intensity[7 * 1024 + d]; m /= 350;
        Assert.Equal(m, enf[7], 1);
    }

    [Fact]
    public void Gpu_Throughput()
    {
        if (!GpuReconstructor.IsAvailable) return;
        var spec = SpectrumFile.Read(Path.Combine(AppContext.BaseDirectory, "20211028_regular_spectrum_150.spectrum"));
        const int Y = 1000, N = 2048;
        var frame = Frame(spec, Y, N);
        using var gpu = new GpuReconstructor(N, Y);
        gpu.SetCalibration(spec, true, true);
        var enf = new float[Y];
        gpu.Process(frame, null, enface: enf, projection: EnFaceProjection.Mean, depthStart: 50, depthEnd: 400);   // warm-up
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 50; i++) gpu.Process(frame, null, enface: enf, projection: EnFaceProjection.Mean, depthStart: 50, depthEnd: 400);
        _out.WriteLine($"GPU en-face only: {sw.Elapsed.TotalMilliseconds / 50:F2} ms per 1000x2048 B-scan");
        sw.Restart();
        var inten = new float[Y * 1024];
        for (int i = 0; i < 50; i++) gpu.Process(frame, inten);
        _out.WriteLine($"GPU with full B-scan download: {sw.Elapsed.TotalMilliseconds / 50:F2} ms");
        var i16 = new short[Y * N]; for (int i = 0; i < i16.Length; i++) i16[i] = frame[i];
        var eng = new OctEngine(); var es = new EngineSettings { AlineCount = Y, RawAlineSize = N, Spectrum = spec };
        eng.Process(OctSystemType.Normal, es, i16);
        sw.Restart();
        for (int i = 0; i < 5; i++) eng.Process(OctSystemType.Normal, es, i16);
        _out.WriteLine($"CPU OCTLib: {sw.Elapsed.TotalMilliseconds / 5:F2} ms");
    }

    // Gaussian-envelope fringe of one reflector at depth bin 200 (linear in k).
    static byte[] GaussFringe(int y, int n)
    {
        var f = new byte[y * n];
        for (int j = 0; j < y; j++)
            for (int i = 0; i < n; i++)
            {
                double env = Math.Exp(-Math.Pow((i - n / 2.0) / (n / 16.0), 2));
                f[j * n + i] = (byte)Math.Clamp(128 + 110 * env * Math.Cos(2 * Math.PI * 200.0 * i / n), 0, 255);
            }
        return f;
    }

    double Fwhm6(GpuReconstructor g, byte[] frame, int y, int n, out double sidelobe)
    {
        var inten = new float[y * (n / 2)]; var phase = new float[y * (n / 2)];
        g.Process(frame, inten, phase);
        var col = new double[n / 2]; for (int d = 0; d < col.Length; d++) col[d] = inten[d];
        int p = 20; for (int d = 20; d < col.Length; d++) if (col[d] > col[p]) p = d;
        double half = col[p] - 6.02; int l = p, r = p;
        while (col[l] > half) l--; while (col[r] > half) r++;
        sidelobe = double.MinValue; for (int d = 20; d < col.Length; d++) if (Math.Abs(d - p) > 8) sidelobe = Math.Max(sidelobe, col[d] - col[p]);
        double wl = l + (half - col[l]) / (col[l + 1] - col[l]), wr = r - (half - col[r]) / (col[r - 1] - col[r]);
        return wr - wl;
    }

    [Fact]
    public void Gpu_WindowAndShaping_ChangePeakShape()
    {
        if (!GpuReconstructor.IsAvailable) { _out.WriteLine("no CUDA GPU - skipped"); return; }
        const int Y = 8, N = 2048;
        var frame = GaussFringe(Y, N);
        using var g = new GpuReconstructor(N, Y);
        g.SetCalibration(null, WindowType.None, true);
        double wNone = Fwhm6(g, frame, Y, N, out double slNone);
        g.SetCalibration(null, WindowType.Hann, true);
        g.SetWindow(WindowType.Hann, true, N / 2.0, N / 2.0);
        double wHann = Fwhm6(g, frame, Y, N, out double slHann);
        g.SetWindow(WindowType.Hamming, true, N / 2.0, N / 2.0);
        double wHam = Fwhm6(g, frame, Y, N, out _);
        _out.WriteLine($"width none {wNone}, hann {wHann}, hamming {wHam}; side lobes none {slNone:F1} dB, hann {slHann:F1} dB");
        Assert.True(wHann > wNone, "Hann widens the main lobe");
        Assert.True(wHam <= wHann, "Hamming main lobe is not wider than Hann");

        // spectral shaping flattens the Gaussian envelope -> narrower peak
        g.SetCalibration(null, WindowType.None, true);
        g.SetWindow(WindowType.None, false, N / 2.0, N / 2.0);
        var env = Enumerable.Range(0, N).Select(i => 128 * Math.Exp(-Math.Pow((i - N / 2.0) / (N / 16.0), 2)) + 1).ToArray();
        g.SetShaping(SpectralShaping.Weights(env, 1.0));
        double wShaped = Fwhm6(g, frame, Y, N, out _);
        _out.WriteLine($"shaped width {wShaped}");
        Assert.True(wShaped < wNone, "shaping narrows the peak");
        g.SetShaping(null);
        Assert.Equal(wNone, Fwhm6(g, frame, Y, N, out _));
    }

    [Fact]
    public void SpectralShaping_Weights_FlattenEnvelope()
    {
        var env = Enumerable.Range(0, 1000).Select(i => 10 + 200 * Math.Exp(-Math.Pow((i - 500) / 150.0, 2))).ToArray();
        var w = SpectralShaping.Weights(env, 1.0, cutoff: 0.0, cap: 100);
        var flat = env.Select((e, i) => e * w[i]).ToArray();
        Assert.True(flat.Max() / flat.Min() < 1.01);
        Assert.Equal(1.0, w.Average(), 3);
    }
}

public class LiveEnFaceTests
{
    [Fact]
    public void LiveEnFace_FillsVolumeRowByRow()
    {
        if (!SdOct.Core.Gpu.GpuReconstructor.IsAvailable) return;
        var specPath = Path.Combine(AppContext.BaseDirectory, "20211028_regular_spectrum_150.spectrum");
        var spec = SpectrumFile.Read(specPath);
        using var session = new SdOct.Core.Acquisition.OctSession(new SdOct.Core.Hardware.SimulatedGalvoDriver(), new SdOct.Core.Hardware.SimulatedCamera(spec));
        SdOct.Core.Acquisition.LiveEnFaceFrame? last = null;
        session.LiveEnFaceChanged += f => last = f;
        var s = new SdOct.Core.Acquisition.OctSettings
        {
            SpectrumPath = specPath, LiveEnFace = true,
            Scan = new SdOct.Core.Scan.ScanSettings { Mode = SdOct.Core.Scan.ScanMode.Oct3D, BScanWidth = 200, BScansPerVolume = 6, AmplitudeY = 1, AmplitudeX = 1 },
        };
        session.Start(s);
        Thread.Sleep(2500);       // 8 ms per B-scan in the simulator... plenty for several volumes
        session.Stop();
        Assert.NotNull(last);
        Assert.Equal(6, last!.Rows); Assert.Equal(200, last.Cols);
        Assert.True(last.Volume >= 1, $"volumes {last.Volume}");
        Assert.True(last.Data.All(v => float.IsFinite(v)));
        Assert.True(last.Data.Count(v => v != 0) > 0.9 * last.Data.Length, "image not filled");
    }
}
