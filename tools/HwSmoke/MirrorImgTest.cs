using System.Drawing;
using System.Drawing.Imaging;
using SdOct.Core.Acquisition;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Processing;
using SdOct.Core.Scan;

/// <summary>Mirror B-scans (no dispersion compensation) for the vendor calibration and for $SDOCT_SPEC, one PNG per window setting.</summary>
public static class MirrorImgTest
{
    public static void Run(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sdoct_hw", "mirrorimg"); Directory.CreateDirectory(dir);
        string docx = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        string? spec = Environment.GetEnvironmentVariable("SDOCT_SPEC");
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(new OctSettings { VendorCalibrationPath = spec is null ? docx : null, SpectrumPath = spec, ExposureTimeUs = 40, UseGpu = true, Window = WindowType.Hann,
            Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = 0, GalvoDelayMs = 2 } });
        Thread.Sleep(900);
        session.DetectLitBand();
        foreach (var (name, w, band, shape) in new[] { ("hann", WindowType.Hann, false, false), ("none", WindowType.None, false, false), ("none_shaped", WindowType.None, true, true), ("none_shaped_disp", WindowType.None, true, true) })
        {
            bool disp = name.EndsWith("_disp");
            session.UpdateProcessing(c => { c.DispersionEnabled = disp; c.DispersionA2 = 0; c.DispersionA3 = -5.3; });
            session.UpdateProcessing(c => { c.ShapingEnabled = false; c.ShapingStrength = 1.0; });
            if (shape) session.UpdateShaping();
            session.UpdateProcessing(c => { c.Window = w; c.WindowBandOnly = band; c.ShapingEnabled = shape; });
            Thread.Sleep(500);
            FrameResult? fr = null; using var ev = new ManualResetEventSlim();
            Action<FrameResult> h = f => { if (f.EngineOk) { fr = f; ev.Set(); } };
            session.FrameReady += h; ev.Wait(5000); session.FrameReady -= h;
            if (fr is null) continue;
            int W = fr.Alines, H = 360;
            int sat = 0; foreach (var v in fr.Raw) if (v >= 255) sat++;
            Console.WriteLine($"   {tag}_{name}: raw max {fr.Raw.Max()}, saturated pixels {100.0 * sat / fr.Raw.Length:F2} %");
            var vals = new List<float>();
            for (int x = 0; x < W; x += 4) for (int y = 30; y < H; y++) vals.Add(fr.Intensity[x * fr.Depth + y]);
            vals.Sort();
            float hi = vals[^1], lo = hi - 55;
            Console.WriteLine($"   {tag}_{name}: display range {lo:F0}..{hi:F0} dB");
            using var bmp = new Bitmap(W, H);
            for (int x = 0; x < W; x++) for (int y = 0; y < H; y++)
            { int g = (int)Math.Clamp((fr.Intensity[x * fr.Depth + y] - lo) * 255 / (hi - lo), 0, 255); bmp.SetPixel(x, y, Color.FromArgb(g, g, g)); }
            string p = Path.Combine(dir, $"{tag}_{name}.png"); bmp.Save(p, ImageFormat.Png); Console.WriteLine(p);
        }
        session.Stop();
    }
}
