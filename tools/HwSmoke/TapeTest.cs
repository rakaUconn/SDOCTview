using System.Drawing;
using System.Drawing.Imaging;
using SdOct.Core.Acquisition;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Processing;
using SdOct.Core.Scan;

/// <summary>Scotch tape in the sample arm: layer peaks, and how dispersion compensation sharpens them.</summary>
public static class TapeTest
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "sdoct_hw", "tape");

    public static List<(int bin, double db)> Peaks(double[] mean, int from, double minAboveFloor = 12, int sep = 6)
    {
        double floor = mean.Skip(mean.Length * 3 / 4).OrderBy(v => v).ElementAt(mean.Length / 8);
        var list = new List<(int, double)>();
        for (int d = from + 1; d < mean.Length - 1; d++)
            if (mean[d] >= mean[d - 1] && mean[d] > mean[d + 1] && mean[d] - floor > minAboveFloor) list.Add((d, mean[d] - floor));
        var kept = new List<(int, double)>();
        foreach (var p in list.OrderByDescending(x => x.Item2)) if (kept.All(k => Math.Abs(k.Item1 - p.Item1) > sep)) kept.Add(p);
        return kept.OrderBy(x => x.Item1).ToList();
    }

    public static double Width6(double[] mean, int p)
    {
        double half = mean[p] - 6.02; int l = p, r = p;
        while (l > 1 && mean[l] > half) l--; while (r < mean.Length - 2 && mean[r] > half) r++;
        double wl = l + (half - mean[l]) / (mean[l + 1] - mean[l]), wr = r - (half - mean[r]) / (mean[r - 1] - mean[r]);
        return wr - wl;
    }

    public static void Run(double amp)
    {
        Directory.CreateDirectory(Out);
        string docx = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(new OctSettings { VendorCalibrationPath = docx, ExposureTimeUs = 40, UseGpu = true, Window = WindowType.Hann,
            Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = amp, GalvoDelayMs = 2 } });
        Thread.Sleep(900);
        FrameResult Grab()
        {
            Thread.Sleep(500);
            FrameResult? fr = null; using var ev = new ManualResetEventSlim();
            Action<FrameResult> h = f => { if (f.EngineOk) { fr = f; ev.Set(); } };
            session.FrameReady += h; ev.Wait(5000); session.FrameReady -= h;
            return fr ?? throw new Exception("no frame");
        }
        double[] Mean(FrameResult fr)
        {
            var m = new double[fr.Depth];
            for (int a = 0; a < fr.Alines; a++) for (int d = 0; d < fr.Depth; d++) m[d] += fr.Intensity[a * fr.Depth + d] / fr.Alines;
            return m;
        }
        void Report(string label, FrameResult fr)
        {
            var m = Mean(fr);
            var pk = Peaks(m, 30);
            Console.WriteLine($"   {label}: " + string.Join("; ", pk.Select(p => $"bin {p.bin} ({p.db:F0} dB, {Width6(m, p.bin) * 0.546:F1} um)")));
            Save(fr, Path.Combine(Out, $"bscan_{label.Replace(' ', '_')}.png"));
        }
        void Layers(string label)
        {
            var fr = Grab(); var m = Mean(fr);
            string One(int centre, string name)
            {
                int p = centre - 8; for (int d = centre - 8; d <= centre + 8; d++) if (m[d] > m[p]) p = d;
                return $"{name} {Width6(m, p) * 0.546:F1} um ({m[p]:F0} dB)";
            }
            Console.WriteLine($"   {label,-44}: {One(121, "front")}; {One(258, "back")}");
            Save(fr, Path.Combine(Out, $"bscan_{label.Replace(' ', '_').Replace('+', '_').Replace(',', '_')}.png"));
        }
        var gband = session.DetectLitBand();
        Console.WriteLine($"   lit band centre {gband?.Center:F1} half width {gband?.HalfWidth:F1}");
        Layers("Hann (default)");
        foreach (var (a2, a3) in new[] { (-1.33, -0.67), (0.0, -0.67), (0.0, 0.67) })
        {
            session.UpdateProcessing(c => { c.DispersionEnabled = true; c.DispersionA2 = a2; c.DispersionA3 = a3; });
            Layers($"manual a2 {a2} a3 {a3}");
        }
        session.UpdateProcessing(c => c.DispersionEnabled = false);
        var r0 = session.EstimateDispersion();
        Console.WriteLine($"   whole A-scan sharpness estimate: a2 {r0.Parameters.A2:F1}, a3 {r0.Parameters.A3:F1}, x{r0.SharpnessAfter / r0.SharpnessBefore:F2}");
        Layers("auto whole A-scan");
        session.UpdateProcessing(c => c.DispersionEnabled = false);
        foreach (var (name, lo, hi) in new[] { ("back surface", 245, 275), ("front surface", 105, 135), ("whole tape", 105, 275) })
        {
            var r = session.EstimateDispersion(minDepthBin: lo, maxDepthBin: hi, gated: true);
            Console.WriteLine($"   gated {name}: a2 {r.Parameters.A2:F1}, a3 {r.Parameters.A3:F1}, peak height x{r.SharpnessAfter / r.SharpnessBefore:F3}, width {r.PeakWidthBefore:F1} -> {r.PeakWidthAfter:F1} bins");
            Layers("gated " + name);
            session.UpdateProcessing(c => c.DispersionEnabled = false);
        }
        foreach (var (name, wt, band, shape, str) in new[] {
            ("None", WindowType.None, false, false, 1.0),
            ("None + shaping 1.0", WindowType.None, true, true, 1.0),
            ("Hamming + shaping 1.0", WindowType.Hamming, true, true, 1.0) })
        {
            session.UpdateProcessing(c => { c.ShapingStrength = str; });
            if (shape) session.UpdateShaping();
            session.UpdateProcessing(c => { c.Window = wt; c.WindowBandOnly = band; c.ShapingEnabled = shape; });
            Layers(name);
            var r = session.EstimateDispersion(minDepthBin: 245, maxDepthBin: 275, gated: true);
            Console.WriteLine($"      gated back-surface dispersion: a2 {r.Parameters.A2:F1}, a3 {r.Parameters.A3:F1}, peak height x{r.SharpnessAfter / r.SharpnessBefore:F3}");
            Layers(name + " + dispersion");
            session.UpdateProcessing(c => c.DispersionEnabled = false);
        }
        session.Stop();
    }

    static void Save(FrameResult fr, string path)
    {
        int w = fr.Alines, h = fr.Depth / 2 + 80;      // upper part of the depth range
        using var bmp = new Bitmap(w, h);
        for (int x = 0; x < w; x++) for (int y = 0; y < h; y++)
        { int g = (int)Math.Clamp((fr.Intensity[x * fr.Depth + y] - 10) * 255 / 60.0, 0, 255); bmp.SetPixel(x, y, Color.FromArgb(g, g, g)); }
        bmp.Save(path, ImageFormat.Png);
    }
}
