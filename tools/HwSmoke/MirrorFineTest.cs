using SdOct.Core.Acquisition;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Processing;
using SdOct.Core.Scan;

/// <summary>Mirror: noise floor of the width measurement and a fine a2/a3 grid around zero, median width over 3 frames.</summary>
public static class MirrorFineTest
{
    public static void Run()
    {
        string docx = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(new OctSettings { VendorCalibrationPath = Environment.GetEnvironmentVariable("SDOCT_SPEC") is null ? docx : null, SpectrumPath = Environment.GetEnvironmentVariable("SDOCT_SPEC"), ExposureTimeUs = 40, UseGpu = true, Window = WindowType.None,
            Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = 0, GalvoDelayMs = 2 } });
        Thread.Sleep(900);
        session.DetectLitBand();
        FrameResult Grab()
        {
            Thread.Sleep(300);
            FrameResult? fr = null; using var ev = new ManualResetEventSlim();
            Action<FrameResult> h = f => { if (f.EngineOk) { fr = f; ev.Set(); } };
            session.FrameReady += h; ev.Wait(5000); session.FrameReady -= h;
            return fr ?? throw new Exception("no frame");
        }
        (double med, double q1, double q3, int bin) Measure()
        {
            var ws = new List<double>(); var bins = new List<int>();
            for (int fi = 0; fi < 3; fi++)
            {
                var fr = Grab();
                for (int a = 0; a < fr.Alines; a += 5)
                {
                    var col = new double[fr.Depth];
                    for (int d = 0; d < col.Length; d++) col[d] = fr.Intensity[a * fr.Depth + d];
                    int p = 40; for (int d = 40; d < col.Length; d++) if (col[d] > col[p]) p = d;
                    double w = TapeTest.Width6(col, p);
                    if (w > 0) { ws.Add(w); bins.Add(p); }
                }
            }
            ws.Sort(); bins.Sort();
            return (ws[ws.Count / 2], ws[ws.Count / 4], ws[ws.Count * 3 / 4], bins[bins.Count / 2]);
        }
        void Set(double a2, double a3) => session.UpdateProcessing(c => { c.DispersionEnabled = a2 != 0 || a3 != 0; c.DispersionA2 = a2; c.DispersionA3 = a3; });

        foreach (var (name, shape) in new[] { ("window None", false), ("window None + shaping 1.0", true) })
        {
            session.UpdateProcessing(c => { c.DispersionEnabled = false; c.Window = WindowType.None; c.WindowBandOnly = shape; c.ShapingStrength = 1.0; c.ShapingEnabled = false; });
            if (shape) { session.UpdateShaping(); session.UpdateProcessing(c => c.ShapingEnabled = true); }
            Console.WriteLine($" -- {name}: repeat at a2=a3=0 (measurement noise)");
            for (int i = 0; i < 4; i++) { var m = Measure(); Console.WriteLine($"      median width {m.med:F2} bins ({m.med * 0.546:F2} um), quartiles {m.q1:F2}..{m.q3:F2}, peak bin {m.bin}"); }
            Console.WriteLine($" -- {name}: fine grid, median width in bins (rows a2, columns a3 = -3 -1.5 0 1.5 3)");
            double best = double.MaxValue, b2 = 0, b3 = 0;
            foreach (var a2 in new[] { -3.0, -1.5, 0, 1.5, 3 })
            {
                var row = new List<string>();
                foreach (var a3 in new[] { -3.0, -1.5, 0, 1.5, 3 })
                {
                    Set(a2, a3); var m = Measure(); row.Add($"{m.med,6:F2}");
                    if (m.med < best) { best = m.med; b2 = a2; b3 = a3; }
                }
                Console.WriteLine($"   a2 {a2,5}: " + string.Join(" ", row));
            }
            Console.WriteLine($"   best: a2 {b2}, a3 {b3}: {best:F2} bins = {best * 0.546:F2} um");
            Set(0, 0); var z = Measure();
            Console.WriteLine($"   reference a2=a3=0 again: {z.med:F2} bins");
        }
        session.Stop();
    }
}
