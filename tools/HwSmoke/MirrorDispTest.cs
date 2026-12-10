using System.Drawing;
using System.Drawing.Imaging;
using SdOct.Core.Acquisition;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Processing;
using SdOct.Core.Scan;

/// <summary>Mirror in the sample arm: axial peak width per window / shaping / dispersion estimator (GPU, vendor C-02233 calibration).</summary>
public static class MirrorDispTest
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "sdoct_hw", "mirrordisp");

    public static void Run()
    {
        Directory.CreateDirectory(Out);
        string docx = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(new OctSettings { VendorCalibrationPath = Environment.GetEnvironmentVariable("SDOCT_SPEC") is null ? docx : null, SpectrumPath = Environment.GetEnvironmentVariable("SDOCT_SPEC"), ExposureTimeUs = 40, UseGpu = true, Window = WindowType.Hann,
            Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = 0, GalvoDelayMs = 2 } });
        Thread.Sleep(900);
        var band = session.DetectLitBand();
        Console.WriteLine($"   lit band centre {band?.Center:F1} half width {band?.HalfWidth:F1}; GPU {session.GpuStatus ?? "ok"}");

        FrameResult Grab()
        {
            Thread.Sleep(400);
            FrameResult? fr = null; using var ev = new ManualResetEventSlim();
            Action<FrameResult> h = f => { if (f.EngineOk) { fr = f; ev.Set(); } };
            session.FrameReady += h; ev.Wait(5000); session.FrameReady -= h;
            return fr ?? throw new Exception("no frame");
        }
        int peakBin = 0;
        // width averaged over 3 frames, per-A-line sub-bin -6 dB width; also side-lobe level and peak above floor
        (double width, double sl, double above) Measure(string label, bool save = false)
        {
            double sw = 0, ssl = 0, sab = 0; int k = 0; FrameResult? last = null;
            for (int fi = 0; fi < 3; fi++)
            {
                var fr = Grab(); last = fr;
                for (int a = 0; a < fr.Alines; a += 5)
                {
                    var col = new double[fr.Depth];
                    for (int d = 0; d < col.Length; d++) col[d] = fr.Intensity[a * fr.Depth + d];
                    int p = 40; for (int d = 40; d < col.Length; d++) if (col[d] > col[p]) p = d;
                    double w = TapeTest.Width6(col, p);
                    double sl = double.MinValue;
                    for (int d = 40; d < col.Length; d++) if (Math.Abs(d - p) > 6) sl = Math.Max(sl, col[d]);
                    var tail = col.Skip(col.Length * 3 / 4).OrderBy(v => v).ToArray();
                    sw += w; ssl += sl - col[p]; sab += col[p] - tail[tail.Length / 2]; k++;
                    if (peakBin == 0) peakBin = p;
                }
            }
            Console.WriteLine($"   {label,-52}: width {sw / k:F2} bins = {sw / k * 0.546:F2} um   sidelobes {ssl / k:F1} dB   peak above floor {sab / k:F1} dB");
            if (save && last != null) Save(last, Path.Combine(Out, "bscan_" + new string(label.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray()).Trim('_') + ".png"));
            return (sw / k, ssl / k, sab / k);
        }

        var settings = new (string name, WindowType w, bool band, bool shape, double str)[]
        {
            ("Hann", WindowType.Hann, false, false, 1),
            ("None", WindowType.None, false, false, 1),
            ("None + shaping 1.0", WindowType.None, true, true, 1),
            ("Hamming + shaping 1.0", WindowType.Hamming, true, true, 1),
        };
        foreach (var s in settings)
        {
            session.UpdateProcessing(c => { c.DispersionEnabled = false; c.ShapingStrength = s.str; });
            if (s.shape) session.UpdateShaping();
            session.UpdateProcessing(c => { c.Window = s.w; c.WindowBandOnly = s.band; c.ShapingEnabled = s.shape; });
            Console.WriteLine($" -- {s.name}");
            Measure("no dispersion compensation", true);
            int lo = Math.Max(peakBin - 15, 20), hi = peakBin + 15;
            foreach (var (name, metric, gated) in new[] {
                ("auto, whole A-scan, sharpness", DispersionMetric.Sharpness, false),
                ("auto, whole A-scan, peak height", DispersionMetric.PeakHeight, false),
                ("auto, gated on mirror, peak height", DispersionMetric.PeakHeight, true) })
            {
                session.UpdateProcessing(c => c.DispersionEnabled = false);
                var r = session.EstimateDispersion(minDepthBin: gated ? lo : 12, maxDepthBin: gated ? hi : int.MaxValue, metric: metric, gated: gated);
                Console.WriteLine($"      {name}: a2 {r.Parameters.A2:F1}, a3 {r.Parameters.A3:F1}, x{r.SharpnessAfter / r.SharpnessBefore:F3}");
                Measure($"   -> {name}", true);
            }
            session.UpdateProcessing(c => c.DispersionEnabled = false);
        }

        // brute-force check: scan a2/a3 on the current best setting and measure the real width
        session.UpdateProcessing(c => { c.Window = WindowType.None; c.WindowBandOnly = true; c.ShapingEnabled = true; c.ShapingStrength = 1.0; });
        double bestW = double.MaxValue, bestA2 = 0, bestA3 = 0;
        Console.WriteLine(" -- manual a2/a3 grid (window None + shaping), width in bins");
        foreach (var a2 in new[] { -20.0, -10, -5, 0, 5, 10, 20 })
        foreach (var a3 in new[] { -10.0, -5, 0, 5, 10 })
        {
            session.UpdateProcessing(c => { c.DispersionEnabled = a2 != 0 || a3 != 0; c.DispersionA2 = a2; c.DispersionA3 = a3; });
            var fr = Grab(); double sw = 0; int k = 0;
            for (int a = 0; a < fr.Alines; a += 10)
            {
                var col = new double[fr.Depth];
                for (int d = 0; d < col.Length; d++) col[d] = fr.Intensity[a * fr.Depth + d];
                int p = 40; for (int d = 40; d < col.Length; d++) if (col[d] > col[p]) p = d;
                sw += TapeTest.Width6(col, p); k++;
            }
            double w = sw / k;
            if (w < bestW) { bestW = w; bestA2 = a2; bestA3 = a3; }
            Console.Write($" {w:F2}");
            if (a3 == 10) Console.WriteLine($"   (a2 {a2})");
        }
        Console.WriteLine($"   best grid point: a2 {bestA2}, a3 {bestA3}: {bestW:F2} bins = {bestW * 0.546:F2} um");
        session.UpdateProcessing(c => { c.DispersionEnabled = bestA2 != 0 || bestA3 != 0; c.DispersionA2 = bestA2; c.DispersionA3 = bestA3; });
        Measure("best grid point, repeat", true);
        session.Stop();
    }

    static void Save(FrameResult fr, string path)
    {
        int w = fr.Alines, h = fr.Depth / 2 + 80;
        using var bmp = new Bitmap(w, h);
        for (int x = 0; x < w; x++) for (int y = 0; y < h; y++)
        { int g = (int)Math.Clamp((fr.Intensity[x * fr.Depth + y] - 10) * 255 / 60.0, 0, 255); bmp.SetPixel(x, y, Color.FromArgb(g, g, g)); }
        bmp.Save(path, ImageFormat.Png);
    }
}
