using SdOct.Core.Acquisition;
using SdOct.Core.Hardware;
using SdOct.Core.Processing;
using SdOct.Core.Scan;

/// <summary>Mirror peak width / side lobes versus window, band-limited window and spectral shaping (GPU, vendor C-02233 calibration).</summary>
public static class WinTest
{
    public static void Run()
    {
        string docx = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(new OctSettings { VendorCalibrationPath = docx, ExposureTimeUs = 40, UseGpu = true,
            Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = 0, GalvoDelayMs = 2 } });
        Thread.Sleep(900);
        var band = session.DetectLitBand();
        Console.WriteLine($"   lit band: centre {band?.Center:F0} +- {band?.HalfWidth:F0} k samples");

        void Measure(string label)
        {
            Thread.Sleep(500);
            FrameResult? fr = null;
            using (var ev = new ManualResetEventSlim())
            {
                Action<FrameResult> h = f => { if (f.EngineOk) { fr = f; ev.Set(); } };
                session.FrameReady += h; ev.Wait(5000); session.FrameReady -= h;
            }
            if (fr is null) { Console.WriteLine($"   {label}: no frame"); return; }
            if (session.GpuStatus != null) Console.WriteLine("   GPU status: " + session.GpuStatus);
            double sp = 0, sw = 0, ssl = 0, sfl = 0; int k = 0;
            for (int a = 0; a < fr.Alines; a += 10)
            {
                var col = new double[fr.Depth];
                for (int d = 0; d < col.Length; d++) col[d] = fr.Intensity[a * fr.Depth + d];
                int p = 40; for (int d = 40; d < col.Length; d++) if (col[d] > col[p]) p = d;
                double half = col[p] - 6.02;
                double l = p, r = p;
                while (l > 1 && col[(int)l] > half) l--; while (r < col.Length - 2 && col[(int)r] > half) r++;
                double wl = l + (half - col[(int)l]) / (col[(int)l + 1] - col[(int)l]);        // sub-bin interpolation
                double wr = r - (half - col[(int)r]) / (col[(int)r - 1] - col[(int)r]);
                // side lobes: highest value beyond 6 bins from the peak (excluding the DC region), floor: median of the upper half
                double sl = double.MinValue;
                for (int d = 40; d < col.Length; d++) if (Math.Abs(d - p) > 6) sl = Math.Max(sl, col[d]);
                var tail = col.Skip(col.Length * 3 / 4).OrderBy(v => v).ToArray();
                sp += col[p]; sw += wr - wl; ssl += sl - col[p]; sfl += col[p] - tail[tail.Length / 2]; k++;
            }
            Console.WriteLine($"   {label,-44}: width {sw / k:F2} bins = {sw / k * 0.546:F2} um   sidelobes {ssl / k:F1} dB   peak above floor {sfl / k:F1} dB");
        }

        foreach (var (name, wt) in new[] { ("None", WindowType.None), ("Hann", WindowType.Hann), ("Hamming", WindowType.Hamming) })
        foreach (var bandOnly in new[] { false, true })
        {
            session.UpdateProcessing(c => { c.Window = wt; c.WindowBandOnly = bandOnly; c.ShapingEnabled = false; });
            Measure($"{name}, {(bandOnly ? "lit band" : "whole line")}");
        }
        foreach (var strength in new[] { 0.5, 1.0, 1.5 })
        foreach (var (name, wt) in new[] { ("None", WindowType.None), ("Hann", WindowType.Hann), ("Hamming", WindowType.Hamming) })
        {
            session.UpdateProcessing(c => { c.ShapingStrength = strength; });
            session.UpdateShaping();
            session.UpdateProcessing(c => { c.Window = wt; c.WindowBandOnly = true; c.ShapingEnabled = true; });
            Measure($"{name}, lit band, shaping {strength:F1}");
        }
        session.Stop();
    }
}
