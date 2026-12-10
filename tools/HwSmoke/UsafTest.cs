using System.Drawing;
using System.Drawing.Imaging;
using SdOct.Core.Acquisition;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Processing;
using SdOct.Core.Scan;

/// <summary>USAF chart in the sample arm: surface depth, axial peak width and en-face image quality per window / shaping setting.</summary>
public static class UsafTest
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "sdoct_hw", "usaf");

    public static void Run(double amp)
    {
        Directory.CreateDirectory(Out);
        string docx = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        Console.WriteLine($"output folder: {Out}");

        // 1. find the chart surface in a B-scan and measure the axial peak width
        int surface; double axialUm;
        using (var s = new OctSession(new NiGalvoDriver(), new OctoplusCamera()))
        {
            s.Start(new OctSettings { VendorCalibrationPath = docx, ExposureTimeUs = 40, UseGpu = true, Window = WindowType.Hann,
                Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = amp, GalvoDelayMs = 2 } });
            Thread.Sleep(900);
            FrameResult? fr = null; using var ev = new ManualResetEventSlim();
            Action<FrameResult> h = f => { if (f.EngineOk && f.Index > 3) { fr = f; ev.Set(); } };
            s.FrameReady += h; ev.Wait(5000); s.FrameReady -= h;
            s.Stop();
            if (fr is null) { Console.WriteLine("no frame"); return; }
            var mean = new double[fr.Depth];
            for (int a = 0; a < fr.Alines; a++) for (int d = 0; d < fr.Depth; d++) mean[d] += fr.Intensity[a * fr.Depth + d] / fr.Alines;
            surface = 40; for (int d = 40; d < fr.Depth; d++) if (mean[d] > mean[surface]) surface = d;
            double floor = mean.Skip(fr.Depth * 3 / 4).OrderBy(v => v).ElementAt(fr.Depth / 8);
            double half = mean[surface] - 6.02; int l = surface, r = surface;
            while (l > 1 && mean[l] > half) l--; while (r < fr.Depth - 2 && mean[r] > half) r++;
            axialUm = (r - l) * 0.546;
            Console.WriteLine($"   chart surface at bin {surface} ({surface * 0.546:F0} um), peak {mean[surface]:F1} dB, floor {floor:F1} dB, mean-profile width {axialUm:F1} um");
        }

        // 2. en-face (max projection through the surface) for each setting
        var cases = new (string name, WindowType w, bool band, bool shape, double strength)[]
        {
            ("hann", WindowType.Hann, false, false, 1),
            ("none", WindowType.None, false, false, 1),
            ("hamming_shaped", WindowType.Hamming, true, true, 1),
            ("none_shaped", WindowType.None, true, true, 1),
        };
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(new OctSettings { VendorCalibrationPath = docx, ExposureTimeUs = 40, UseGpu = true, LiveEnFace = true,
            LiveProjection = EnFaceProjection.Max, LiveDepthStart = Math.Max(surface - 12, 20), LiveDepthEnd = surface + 12,
            Scan = new ScanSettings { Mode = ScanMode.Oct3D, BScanWidth = 1000, BScansPerVolume = 200, CameraSpeedHz = 10000, AmplitudeX = amp, AmplitudeY = amp, GalvoDelayMs = 2, GalvoPhase = 350 } });
        LiveEnFaceFrame? last = null;
        session.LiveEnFaceChanged += f => last = f;
        Thread.Sleep(2500);
        session.DetectLitBand();
        foreach (var c in cases)
        {
            session.UpdateProcessing(x => { x.ShapingStrength = c.strength; });
            if (c.shape) session.UpdateShaping();
            session.UpdateProcessing(x => { x.Window = c.w; x.WindowBandOnly = c.band; x.ShapingEnabled = c.shape; });
            Thread.Sleep(300);
            LiveEnFaceFrame? f2 = null;
            for (int i = 0; i < 300; i++)                   // wait until the volume has been refilled after the settings change
            {
                var t = last;
                if (t is not null && t.Volume >= 1) { f2 = new LiveEnFaceFrame { Rows = t.Rows, Cols = t.Cols, Volume = t.Volume, Data = (float[])t.Data.Clone(), Dropped = t.Dropped }; break; }
                Thread.Sleep(100);
            }
            if (f2 is null) { Console.WriteLine($"   {c.name}: no complete en-face"); continue; }
            var d = f2.Data; int rows = f2.Rows, cols = f2.Cols;
            var sorted = d.Where(v => v != 0).OrderBy(v => v).ToArray();
            double p1 = sorted[sorted.Length / 50], p99 = sorted[sorted.Length * 98 / 100];
            double gm = 0; int n = 0;
            for (int y = 1; y < rows - 1; y++) for (int x = 1; x < cols - 1; x++)
            { double gx = d[y * cols + x + 1] - d[y * cols + x - 1], gy = d[(y + 1) * cols + x] - d[(y - 1) * cols + x]; gm += Math.Sqrt(gx * gx + gy * gy); n++; }
            Console.WriteLine($"   {c.name,-16}: volume {f2.Volume}, contrast p98-p2 {p99 - p1:F1} dB, mean edge gradient {gm / n:F2} dB/px, dropped {f2.Dropped}");
            Save(d, rows, cols, (float)p1, (float)p99, Path.Combine(Out, $"enface_{c.name}.png"));
        }
        session.Stop();
    }

    static void Save(float[] data, int rows, int cols, float min, float max, string path)
    {
        using var bmp = new Bitmap(cols, rows, PixelFormat.Format24bppRgb);
        float sc = max > min ? 255f / (max - min) : 0;
        for (int y = 0; y < rows; y++) for (int x = 0; x < cols; x++)
        { int g = (int)Math.Clamp((data[y * cols + x] - min) * sc, 0, 255); bmp.SetPixel(x, y, Color.FromArgb(g, g, g)); }
        bmp.Save(path, ImageFormat.Png);
    }
}
