using System.Drawing;
using System.Drawing.Imaging;
using SdOct.Core.Acquisition;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Oct;
using SdOct.Core.Processing;
using SdOct.Core.Scan;
using SdOct.Core.Spectrum;

/// <summary>End-to-end checks on the real instrument (light on). Images and a log go to %TEMP%\sdoct_hw.</summary>
public static class Full
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "sdoct_hw");
    public const string SpecPath = @"C:\SDOCT_Octoplus[2021] Folder\LABVIEW CODES\new SDOCT codes [Octoplus] (2021)\subVIs\20211028_regular_spectrum_150.spectrum";

    public static void Run(string[] args)
    {
        Directory.CreateDirectory(Out);
        Console.WriteLine($"output folder: {Out}");
        double amp = 1.0;
        Step("1. single B-scan from the instrument + GPU vs OCTLib", () => BScanAndCompare(amp));
        Step("2. background capture / subtraction", () => Background(amp));
        Step("3. live en-face (GPU), 3D OCT 100 B-scans", () => LiveEnFace(amp));
        Step("4. save a 3D volume, offline en-face from files vs live", () => SaveAndCompare(amp));
        Step("5. spectrum calibration from the live fringe (analyzer algorithm)", SpectrumCal);
        Step("6. exposure change while running", () => ExposureChange(amp));
        if (args.Contains("more")) {
            Step("7. image processing modes on real data", () => Modes(amp));
            Step("8. 3D OCE live en-face", () => Oce(amp));
            Step("9. B-scan display rate GPU vs CPU", () => Rates(amp));
        }
    }

    public static void Mirror(double startNm, double endNm, uint hz = 10000, double expo = 99)
    {
        Directory.CreateDirectory(Out);
        using var src = new SpectrumFrameSource(new NiGalvoDriver(), new OctoplusCamera());
        var frames = new List<byte[]>();
        src.FrameReady += f => { lock (frames) if (frames.Count < 6) frames.Add(f); };
        src.Start(hz, expo);
        for (int i = 0; i < 100 && frames.Count < 6; i++) Thread.Sleep(100);
        src.Stop();
        var f0 = frames[0];
        Console.WriteLine($"captured {frames.Count} frames at {hz} Hz / {expo} us; raw max {frames.Max(f => (int)f.Max())}");
        var (lo, hi) = SpectrumCalibrator.DetectIlluminatedRange(f0, 1000, 2048);
        Console.WriteLine($"illuminated pixel range: {lo} .. {hi} ({hi - lo} of 2048 pixels)");
        SpectrumSettings CfgFull(int order) => new() { StartWavelengthNm = startNm, EndWavelengthNm = endNm, PolynomialOrder = order, StartIndex = 0, EndIndex = 2048, PinEndsToRange = true };
        SpectrumSettings CfgLit(int order) => new() { StartWavelengthNm = startNm, EndWavelengthNm = endNm, PolynomialOrder = order, StartIndex = lo, EndIndex = hi, PinEndsToRange = true };
        Console.WriteLine("-- hypothesis A: start/end wavelength belong to pixel 0 and 2047 (whole sensor); phase measured in the lit window only");
        foreach (var order in new[] { 2, 3, 4 })
        {
            var r = SpectrumCalibrator.Analyze(f0, 1000, 2048, CfgFull(order));
            Console.WriteLine($"   order {order}: wavelength at pixel 0/{lo}/{hi - 1}/2047: {r.FullFitted[0]:F1} / {r.FullFitted[lo]:F1} / {r.FullFitted[hi - 1]:F1} / {r.FullFitted[^1]:F1} nm; nonlinearity {Nonlin(r.FullFitted):F2} nm p-p");
        }
        var res = SpectrumCalibrator.Analyze(f0, 1000, 2048, CfgFull(3));
        var allA = frames.Select(f => SpectrumCalibrator.Analyze(f, 1000, 2048, CfgFull(3)).FullFitted).ToList();
        double sdA = 0; for (int i = 0; i < 2048; i += 8) { double m = allA.Average(x => x[i]); sdA = Math.Max(sdA, Math.Sqrt(allA.Average(x => (x[i] - m) * (x[i] - m)))); }
        Console.WriteLine($"   repeatability of the whole-sensor calibration over {allA.Count} frames: worst per-pixel SD {sdA:F3} nm");
        Console.WriteLine("-- hypothesis B: start/end wavelength belong to the ends of the lit pixel range");
        foreach (var order in new[] { 2, 3, 4 })
        {
            var rb = SpectrumCalibrator.Analyze(f0, 1000, 2048, CfgLit(order));
            Console.WriteLine($"   order {order}: wavelength at lit pixels {lo}/{(lo + hi) / 2}/{hi - 1}: {rb.FullFitted[lo]:F1} / {rb.FullFitted[(lo + hi) / 2]:F1} / {rb.FullFitted[hi - 1]:F1} nm; nonlinearity in lit range {Nonlin(rb.FullFitted[lo..hi]):F2} nm p-p; model c = [{string.Join(", ", (rb.ModelCoefficients ?? Array.Empty<double>()).Select(v => v.ToString("F1")))}] +- [{string.Join(", ", (rb.ModelCoefficientSpread ?? Array.Empty<double>()).Select(v => v.ToString("F1")))}] nm");
        }
        var resB = SpectrumCalibrator.Analyze(f0, 1000, 2048, CfgLit(2));
        var allB = frames.Select(f => SpectrumCalibrator.Analyze(f, 1000, 2048, CfgLit(2)).FullFitted).ToList();
        double sdB = 0; for (int i = lo; i < hi; i += 8) { double m = allB.Average(x => x[i]); sdB = Math.Max(sdB, Math.Sqrt(allB.Average(x => (x[i] - m) * (x[i] - m)))); }
        Console.WriteLine($"   repeatability over {allB.Count} frames: worst per-pixel SD {sdB:F3} nm");

        (double peak, double width, int bin) Metrics(double[] a)
        {
            int p = 8; for (int d = 8; d < a.Length; d++) if (a[d] > a[p]) p = d;
            double half = a[p] - 6.02; int l = p, rr = p;
            while (l > 0 && a[l] > half) l--; while (rr < a.Length - 1 && a[rr] > half) rr++;
            return (a[p], rr - l, p);
        }
        string Test(string name, double[] spectrum)
        {
            var o = OctOps.SimpleLinFftU8(f0, 1000, 2048, spectrum, true, true);
            double sp = 0, sw = 0, sb = 0; int k = 0;
            for (int a = 0; a < 1000; a += 20) { var m = Metrics(o.Skip(a * 1024).Take(1024).ToArray()); sp += m.peak; sw += m.width; sb += m.bin; k++; }
            return $"   mirror A-scan, {name}: peak {sp / k:F1} dB at bin {sb / k:F1}, -6 dB width {sw / k:F2} bins";
        }
        var linFull = new double[2048]; for (int i = 0; i < 2048; i++) linFull[i] = startNm + (endNm - startNm) * i / 2047.0;
        var kFull = new double[2048]; { double kS = 1 / startNm, kE = 1 / endNm; for (int i = 0; i < 2048; i++) kFull[i] = 1 / (kS + (kE - kS) * i / 2047.0); }
        Console.WriteLine(Test("A: calibrated whole-sensor model", res.FullFitted));
        Console.WriteLine(Test("A0: whole sensor linear in wavelength", linFull));
        Console.WriteLine(Test("A1: whole sensor linear in wavenumber", kFull));
        Console.WriteLine(Test("B: lit-range, 1-parameter model (stepwise)", resB.StepWise));
        var litLinL = new double[2048]; var litLinK = new double[2048];
        for (int i = 0; i < 2048; i++) { double u = Math.Clamp((i - lo) / (double)(hi - lo - 1), 0, 1); litLinL[i] = startNm + (endNm - startNm) * u; litLinK[i] = 1 / (1 / startNm + (1 / endNm - 1 / startNm) * u); }
        Console.WriteLine(Test("B0: lit range linear in wavelength", litLinL));
        Console.WriteLine(Test("B1: lit range linear in wavenumber", litLinK));
        foreach (var c1 in new[] { -60.0, -45, -28, -15, 0, 15 })
        {
            var sp = new double[2048];
            for (int i = 0; i < 2048; i++) { double u = Math.Clamp((i - lo) / (double)(hi - lo - 1), 0, 1); sp[i] = SpectrumCalibrator.ModelWavelength(u, startNm, endNm, new[] { c1 }); }
            Console.WriteLine(Test($"   scan c1 = {c1,5:F0} nm", sp));
        }
        var seg = f0.AsSpan(0, 2048).ToArray().Select((b, i) => i >= lo && i < hi ? (double)b : 0).ToArray();
        var plain = PhaseTools.RealFftMagnitude(seg, 1024, true); var mp = Metrics(plain);
        Console.WriteLine($"   mirror A-scan, plain FFT (no k-linearisation), one A-line: peak {mp.peak:F1} dB at bin {mp.bin}, -6 dB width {mp.width} bins");

        void Write(string name, double[] v) => File.WriteAllLines(Path.Combine(Out, name), v.OrderBy(x => x).Select(x => x.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)));
        Write($"mirror_{startNm:F0}-{endNm:F0}_full_fit.spectrum", res.FullFitted);
        Write($"mirror_{startNm:F0}-{endNm:F0}_regular.spectrum", res.RegularFull);
        var strict = (double[])resB.StepWise.Clone(); for (int i = 1; i < strict.Length; i++) if (strict[i] <= strict[i - 1]) strict[i] = strict[i - 1] + 1e-6;
        Write($"mirror_{startNm:F0}-{endNm:F0}_stepwise.spectrum", strict);
        var calDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration");
        Directory.CreateDirectory(calDir);
        File.WriteAllLines(Path.Combine(calDir, $"SDoct{startNm:F0}-{endNm:F0}_mirror_stepwise.spectrum"), strict.Select(x => x.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)));
        Console.WriteLine($"   stepwise spectrum for the OCT program also written to {Path.GetFullPath(calDir)}");
        {
            // same frame, same strictly increasing spectrum: OCTLib (CPU) vs GPU
            var cpuI = OctOps.SimpleLinFftU8(f0, 1000, 2048, strict, true, true);
            using var g = new GpuReconstructor(2048, 1000); g.SetCalibration(strict, true, true);
            var gi = new float[1000 * 1024]; g.Process(f0, gi);
            double[] Row(int a, bool gpu) => Enumerable.Range(0, 1024).Select(d => gpu ? (double)gi[a * 1024 + d] : cpuI[a * 1024 + d]).ToArray();
            foreach (var gpu in new[] { false, true })
            {
                double sp = 0, sw = 0; int k = 0;
                for (int a = 0; a < 1000; a += 20) { var m = Metrics(Row(a, gpu)); sp += m.peak; sw += m.width; k++; }
                Console.WriteLine($"   same frame, strict stepwise spectrum, {(gpu ? "GPU" : "OCTLib")}: peak {sp / k:F1} dB, width {sw / k:F2} bins");
            }
            double md = 0; for (int i = 0; i < gi.Length; i++) if (i % 1024 > 2) md += Math.Abs(gi[i] - cpuI[i]); Console.WriteLine($"   GPU vs OCTLib mean |diff| with this spectrum: {md / gi.Length:F4} dB");
        }
        // through the OCT pipeline (GPU path) with this spectrum
        foreach (var (label, path) in new[] { ("new 625-775 stepwise", Path.Combine(Out, $"mirror_{startNm:F0}-{endNm:F0}_stepwise.spectrum")), ("old 720-890 file", SpecPath) })
        {
            using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
            session.Start(new OctSettings { SpectrumPath = path, ExposureTimeUs = 99, Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = 0, GalvoDelayMs = 2 } });
            Thread.Sleep(600);
            var fr = WaitFrame(session);
            session.Stop();
            if (fr is null) { Console.WriteLine($"   {label}: no frame"); continue; }
            double sp = 0, sw = 0, sb = 0; int k = 0;
            for (int a = 0; a < fr.Alines; a += 20)
            {
                var col = fr.Intensity.Skip(a * fr.Depth).Take(fr.Depth).Select(v => (double)v).ToArray();
                var m = Metrics(col); sp += m.peak; sw += m.width; sb += m.bin; k++;
            }
            Console.WriteLine($"   OCT pipeline with {label}: mirror peak {sp / k:F1} dB at bin {sb / k:F1}, -6 dB width {sw / k:F2} bins");
        }
        var row = f0.Take(2048).Select(b => (float)b).ToArray();
        SaveGray(row, 1, 2048, 0, Math.Max(row.Max(), 1), Path.Combine(Out, "mirror_fringe.png"), transpose: false);
        Console.WriteLine($"   spectra written to {Out}");
    }

    public static void Vendor()
    {
        string cal = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration"));
        var cases = new (string label, string spectrum, string vendor)[]
        {
            ("own mirror calibration, stepwise 625-775 nm", Path.Combine(cal, "SDoct625-775_mirror_stepwise.spectrum"), ""),
            ("vendor pixel map  C-00403 (txt)", SpecPath, Path.Combine(cal, "vendor", "calibration_C-00403_111317.txt")),
            ("vendor polynomial C-02233 (docx)", SpecPath, Path.Combine(cal, "vendor", "C-02233 Calibration Report.docx")),
            ("converted vendor .spectrum (C-02233)", Path.Combine(cal, "SDoct_C-02233_vendor.spectrum"), ""),
            ("old 720-890 nm spectrum file", SpecPath, ""),
        };
        foreach (var useGpu in new[] { true, false })
        foreach (var (label, spectrum, vendor) in cases)
        {
            using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
            session.Start(new OctSettings { SpectrumPath = spectrum, VendorCalibrationPath = vendor, UseGpu = useGpu, ExposureTimeUs = 99,
                Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = 0, GalvoDelayMs = 2 } });
            Thread.Sleep(600);
            var fr = WaitFrame(session);
            session.Stop();
            if (fr is null) { Console.WriteLine($"   {label}: no frame"); continue; }
            double sp = 0, sw = 0, sb = 0; int k = 0;
            for (int a = 0; a < fr.Alines; a += 20)
            {
                var col = fr.Intensity.Skip(a * fr.Depth).Take(fr.Depth).Select(v => (double)v).ToArray();
                int lo0 = 40; int p = lo0; for (int d = lo0; d < col.Length; d++) if (col[d] > col[p]) p = d;
                double half = col[p] - 6.02; int l = p, r = p;
                while (l > 0 && col[l] > half) l--; while (r < col.Length - 1 && col[r] > half) r++;
                sp += col[p]; sw += r - l; sb += p; k++;
            }
            Console.WriteLine($"   {(useGpu ? "GPU" : "CPU")}  {label,-46}: mirror peak {sp / k:F1} dB at bin {sb / k:F1}, -6 dB width {sw / k:F2} bins   [{session.Vendor?.Description}]");
        }
    }

    /// <summary>Offline: compare the calibrations on saved frames (USAF target with a flat reflecting surface), no hardware needed.</summary>
    public static void VendorOffline()
    {
        string cal = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration"));
        var dir = Path.Combine(Out, "volume");
        var frames = Enumerable.Range(0, 8).Select(i => File.ReadAllBytes(Path.Combine(dir, $"frame{i * 5:D7}.SDOCT.dat"))).ToList();
        var own = SpectrumFile.Read(Path.Combine(cal, "SDoct625-775_mirror_stepwise.spectrum"));
        var old = SpectrumFile.Read(SpecPath);
        var poly = SdOct.Core.Processing.VendorCalibration.Load(Path.Combine(cal, "vendor", "C-02233 Calibration Report.docx")).WavelengthPerPixel(2048);
        var map = SdOct.Core.Processing.VendorCalibration.Load(Path.Combine(cal, "vendor", "calibration_C-00403_111317.txt")).PixelMap;
        using var g = new GpuReconstructor(2048, 1000);
        var inten = new float[1000 * 1024];
        void Run(string label, Action setup)
        {
            setup();
            var mean = new double[1024]; int n = 0;
            foreach (var f in frames)
            {
                g.Process(f, inten);
                for (int a = 0; a < 1000; a++) { for (int d = 0; d < 1024; d++) mean[d] += inten[a * 1024 + d]; n++; }
            }
            for (int d = 0; d < 1024; d++) mean[d] /= n;
            int lo = 12; int p = lo; for (int d = lo; d < 1024; d++) if (mean[d] > mean[p]) p = d;
            double half = mean[p] - 6.02; int l = p, r = p;
            while (l > 0 && mean[l] > half) l--; while (r < 1023 && mean[r] > half) r++;
            double floor = mean.Skip(700).Average();
            Console.WriteLine($"   {label,-44}: surface peak at bin {p,4}, {mean[p]:F1} dB ({mean[p] - floor:F1} dB above floor), -6 dB width {r - l} bins");
        }
        Run("old 720-890 nm file", () => g.SetCalibration(old, true, true));
        Run("own mirror calibration (stepwise 625-775)", () => g.SetCalibration(own, true, true));
        Run("vendor polynomial C-02233 (docx)", () => g.SetCalibration(poly, true, true));
        Run("converted C-02233 .spectrum file", () => g.SetCalibration(SpectrumFile.Read(Path.Combine(cal, "SDoct_C-02233_vendor.spectrum")), true, true));
        Run("vendor pixel map C-00403 (txt)", () => g.SetPixelMap(map, true, true));
        Run("no k-linearisation (pixel index linear)", () => g.SetPixelMap(Enumerable.Range(0, 2048).Select(i => (double)i).ToArray(), true, true));
    }

    public static void Dispersion()
    {
        string docx = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(new OctSettings { VendorCalibrationPath = docx, ExposureTimeUs = 40,
            Scan = new ScanSettings { Mode = ScanMode.Oct2D, BScanWidth = 1000, CameraSpeedHz = 10000, AmplitudeX = 0, GalvoDelayMs = 2 } });
        Thread.Sleep(700);
        (double peak, double width, double bin, double[] mean) Measure(string label)
        {
            var fr = WaitFrame(session, f => f.Index > 3)!;
            double sp = 0, sw = 0, sb = 0; int k = 0; var mean = new double[fr.Depth];
            for (int a = 0; a < fr.Alines; a += 10)
            {
                var col = fr.Intensity.Skip(a * fr.Depth).Take(fr.Depth).Select(v => (double)v).ToArray();
                for (int d = 0; d < col.Length; d++) mean[d] += col[d];
                int lo0 = 40; int p = lo0; for (int d = lo0; d < col.Length; d++) if (col[d] > col[p]) p = d;
                double half = col[p] - 6.02; int l = p, r = p;
                while (l > 0 && col[l] > half) l--; while (r < col.Length - 1 && col[r] > half) r++;
                sp += col[p]; sw += r - l; sb += p; k++;
            }
            for (int d = 0; d < mean.Length; d++) mean[d] /= k;
            Console.WriteLine($"   {label}: peak {sp / k:F1} dB at bin {sb / k:F1}, -6 dB width {sw / k:F2} bins = {sw / k * 0.546:F2} um (0.546 um/bin)");
            return (sp / k, sw / k, sb / k, mean);
        }
        var before = Measure("without dispersion compensation");
        var sw2 = System.Diagnostics.Stopwatch.StartNew();
        var res = session.EstimateDispersion();
        Console.WriteLine($"   estimate ({sw2.Elapsed.TotalSeconds:F2} s, {res.Evaluations} trials): a2 {res.Parameters.A2:F2}, a3 {res.Parameters.A3:F2}; lit pixels {res.LitStart}..{res.LitEnd}; k range centre {res.Parameters.Center:F0} +- {res.Parameters.HalfWidth:F0}; sharpness x{res.SharpnessAfter / res.SharpnessBefore:F2}; width {res.PeakWidthBefore} -> {res.PeakWidthAfter}");
        Thread.Sleep(600);
        var after = Measure("with dispersion compensation (auto)");
        // a second estimate from the compensated state should find nothing more to do (a2, a3 near the same)
        session.Stop();
        Console.WriteLine($"   improvement: peak +{after.peak - before.peak:F1} dB, width {before.width:F2} -> {after.width:F2} bins ({before.width * 0.546:F2} -> {after.width * 0.546:F2} um)");
    }

    public static void Envelope()
    {
        using var src = new SpectrumFrameSource(new NiGalvoDriver(), new OctoplusCamera());
        byte[]? f = null; using var ev = new ManualResetEventSlim(); int n = 0;
        src.FrameReady += fr => { if (++n == 3) { f = fr; ev.Set(); } };
        src.Start(10000, 99); ev.Wait(6000); src.Stop();
        if (f is null) { Console.WriteLine("no frame"); return; }
        var spec = SdOct.Core.Processing.VendorCalibration.Load(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx")).WavelengthPerPixel(2048);
        var mean = new double[2048];
        for (int x = 0; x < 2048; x++) { double m = 0; for (int y = 0; y < 1000; y++) m += f[y * 2048 + x]; mean[x] = m / 1000; }
        // the fringe rides on the spectral envelope: smooth over ~30 pixels to remove the fringes
        var env = new double[2048];
        for (int i = 0; i < 2048; i++) { double a = 0; int c = 0; for (int k = Math.Max(0, i - 15); k <= Math.Min(2047, i + 15); k++) { a += mean[k]; c++; } env[i] = a / c; }
        int pk = Array.IndexOf(env, env.Max()); double half = env[pk] / 2;
        int l = pk; while (l > 0 && env[l] > half) l--; int r = pk; while (r < 2047 && env[r] > half) r++;
        double tenth = env[pk] / 10; int l10 = pk; while (l10 > 0 && env[l10] > tenth) l10--; int r10 = pk; while (r10 < 2047 && env[r10] > tenth) r10++;
        Console.WriteLine($"envelope peak at pixel {pk} ({spec[pk]:F1} nm), max {env[pk]:F1} grey levels");
        Console.WriteLine($"FWHM: pixels {l}..{r} = {r - l} px = {spec[r] - spec[l]:F1} nm ({spec[l]:F1} .. {spec[r]:F1} nm)");
        Console.WriteLine($"10% level: pixels {l10}..{r10} = {r10 - l10} px = {spec[r10] - spec[l10]:F1} nm");
        double mid = (spec[l] + spec[r]) / 2, bw = spec[r] - spec[l];
        Console.WriteLine($"coherence-limited axial resolution for a Gaussian of this FWHM: {0.4413 * mid * mid / bw / 1000:F2} um in air");
    }

    public static void Sweep()
    {
        foreach (var (hz, expo) in new[] { (50000u, 19.0), (20000u, 49.0), (10000u, 99.0), (5000u, 199.0) })
        {
            using var src = new SpectrumFrameSource(new NiGalvoDriver(), new OctoplusCamera());
            byte[]? f = null;
            using var ev = new ManualResetEventSlim();
            int n = 0;
            src.FrameReady += fr => { if (++n == 3) { f = fr; ev.Set(); } };
            src.Start(hz, expo);
            ev.Wait(6000);
            src.Stop();
            if (f is null) { Console.WriteLine($"   {hz} Hz: no frame"); continue; }
            var col = new double[16];
            for (int c = 0; c < 16; c++) { double m = 0; for (int y = 0; y < 1000; y++) for (int x = c * 128; x < c * 128 + 128; x++) m += f[y * 2048 + x]; col[c] = m / (1000 * 128); }
            Console.WriteLine($"   {hz} Hz, exposure {expo} us ({src.CameraInfo!.ExposureTimeUs} read back): max {f.Max()}, mean {f.Select(b => (double)b).Average():F2}, zeros {f.Count(b => b == 0) * 100.0 / f.Length:F0}%");
            Console.WriteLine("      mean per 128-pixel block: " + string.Join(" ", col.Select(v => v.ToString("F1"))));
        }
    }

    static bool Monotonic(double[] a) { bool up = a[^1] > a[0]; for (int i = 1; i < a.Length; i++) if ((a[i] > a[i - 1]) != up) return false; return true; }
    static double Nonlin(double[] a) { double mx = double.MinValue, mn = double.MaxValue; for (int i = 0; i < a.Length; i++) { double d = a[i] - (a[0] + (a[^1] - a[0]) * i / (a.Length - 1)); mx = Math.Max(mx, d); mn = Math.Min(mn, d); } return mx - mn; }

    static void Modes(double amp)
    {
        foreach (var (mode, phaseCorr) in new[] { (ImageProcessing.None, false), (ImageProcessing.None, true), (ImageProcessing.SimpleDoppler, false), (ImageProcessing.Doppler, false), (ImageProcessing.Variance, false), (ImageProcessing.Contrast, false) })
        {
            using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
            var s = Settings(ScanMode.Oct2D, amp);
            s.ImageProcessing = mode; s.PhaseCorrection = phaseCorr; s.CalibrationDepthLevel = 64; s.CellHeight = 4; s.CellWidth = 4; s.IntensityMin = 10; s.IntensityMax = 90;
            session.Start(s);
            Thread.Sleep(400);
            var f = WaitFrame(session);
            session.Stop();
            if (f is null) { Console.WriteLine($"   {mode}{(phaseCorr ? " + phase correction" : "")}: no frame"); continue; }
            string img = f.Image.Length > 0 ? $", image {f.ImageRows}x{f.ImageCols} {f.Image.Min():F2}..{f.Image.Max():F2}" : "";
            Console.WriteLine($"   {mode}{(phaseCorr ? " + phase correction" : "")}: ok, phase {f.Phase.Min():F2}..{f.Phase.Max():F2}{img}");
            if (f.Image.Length > 0) SaveGray(f.Image, f.ImageRows, f.ImageCols, f.Image.Min(), Math.Max(f.Image.Max(), f.Image.Min() + 1e-3f), Path.Combine(Out, $"mode_{mode}.png"));
        }
    }

    static void Oce(double amp)
    {
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        var s = Settings(ScanMode.Oce3D, amp, 200, 1);
        s.Scan.Oce3DXPoints = 20; s.Scan.Oce3DYPoints = 20; s.LiveEnFace = true; s.LiveDepthStart = 20; s.LiveDepthEnd = 300;
        LiveEnFaceFrame? last = null;
        session.LiveEnFaceChanged += f => last = f;
        session.Start(s);
        Console.WriteLine($"   plan: {session.Plan!.SamplesPerCycle} samples/cycle, B-scan period {session.Plan.BScanPeriodMs:F2} ms, total B-scans {session.Plan.TotalBScans}");
        Thread.Sleep(5000);
        session.Stop();
        if (last is null) { Console.WriteLine("   no frame"); return; }
        Console.WriteLine($"   {last.Rows}x{last.Cols} (OCE={last.IsOce}): processed {last.Processed}, dropped {last.Dropped}, range {last.Data.Min():F1}..{last.Data.Max():F1}");
        var v = last.Data.Where(x => x > -50).ToArray();
        SaveGray(last.Data, last.Rows, last.Cols, v.Min(), v.Max(), Path.Combine(Out, "oce_live.png"), transpose: false);
    }

    static void Rates(double amp)
    {
        foreach (var gpu in new[] { true, false })
        {
            using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
            var s = Settings(ScanMode.Oct2D, amp);
            s.UseGpu = gpu;
            int n = 0; session.FrameReady += f => n++;
            session.Start(s);
            Thread.Sleep(5000);
            Console.WriteLine($"   GPU={gpu}: acquired {session.AcquiredFrames}, displayed {n} ({n / 5.0:F1}/s), dropped {session.DroppedFrames}");
            session.Stop();
        }
    }

    static void Step(string name, Action a)
    {
        Console.WriteLine($"\n=== {name}");
        try { a(); } catch (Exception ex) { Console.WriteLine("   FAILED: " + ex.Message); }
    }

    static OctSettings Settings(ScanMode mode, double amp, int width = 1000, int bpv = 1) => new()
    {
        SpectrumPath = SpecPath, ExposureTimeUs = 20,
        Scan = new ScanSettings { Mode = mode, BScanWidth = (uint)width, BScansPerVolume = bpv, AmplitudeX = amp, AmplitudeY = amp, GalvoDelayMs = 2, GalvoPhase = 350 },
    };

    static FrameResult? WaitFrame(OctSession s, Func<FrameResult, bool>? ok = null, int ms = 6000)
    {
        FrameResult? got = null;
        using var ev = new ManualResetEventSlim();
        Action<FrameResult> h = f => { if (f.EngineOk && (ok is null || ok(f))) { got = f; ev.Set(); } };
        s.FrameReady += h;
        ev.Wait(ms);
        s.FrameReady -= h;
        return got;
    }

    // ---------------------------------------------------------------------------------------------- 1
    static void BScanAndCompare(double amp)
    {
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Start(Settings(ScanMode.Oct2D, amp));
        Thread.Sleep(500);
        var f = WaitFrame(session);
        session.Stop();
        if (f is null) { Console.WriteLine("   no frame"); return; }
        Console.WriteLine($"   frame: raw {f.Raw.Min()}..{f.Raw.Max()}, intensity {f.Intensity.Min():F1}..{f.Intensity.Max():F1} dB");
        SaveGray(f.Intensity, f.Alines, f.Depth, 20, 90, Path.Combine(Out, "bscan_gpu.png"));

        // same raw data through OCTLib (CPU)
        var spec = SpectrumFile.Read(SpecPath);
        var cpu = new OctEngine().Process(OctSystemType.Normal,
            new EngineSettings { AlineCount = f.Alines, RawAlineSize = 2048, Spectrum = spec }, f.Raw);
        double sum = 0, max = 0; int n = 0;
        for (int i = 0; i < f.Intensity.Length; i++)
        {
            if (i % f.Depth < 3) continue;
            double e = Math.Abs(f.Intensity[i] - cpu.Intensity[i]); sum += e; n++; max = Math.Max(max, e);
        }
        Console.WriteLine($"   GPU vs OCTLib on real data: mean |diff| {sum / n:F5} dB, max {max:F3} dB");
        // where is the signal?
        var prof = new double[f.Depth];
        for (int d = 0; d < f.Depth; d++) { double m = 0; for (int a = 0; a < f.Alines; a++) m += f.Intensity[a * f.Depth + d]; prof[d] = m / f.Alines; }
        int peak = 5; for (int d = 5; d < f.Depth; d++) if (prof[d] > prof[peak]) peak = d;
        Console.WriteLine($"   mean depth profile peak at bin {peak} ({prof[peak]:F1} dB), noise floor ~{prof.Skip(800).Average():F1} dB");
    }

    // ---------------------------------------------------------------------------------------------- 2
    static void Background(double amp)
    {
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        var s = Settings(ScanMode.Oct2D, amp);
        session.Start(s);
        Thread.Sleep(500);
        var before = WaitFrame(session);
        session.CaptureBackground();
        Thread.Sleep(800);
        session.UpdateProcessing(c => c.BackgroundSubtraction = true);
        Thread.Sleep(600);
        var after = WaitFrame(session, f => f.Index > (before?.Index ?? 0) + 3);
        session.Stop();
        if (before is null || after is null) { Console.WriteLine("   missing frame"); return; }
        double Dc(FrameResult f) { double m = 0; for (int a = 0; a < f.Alines; a++) for (int d = 3; d < 12; d++) m += f.Intensity[a * f.Depth + d]; return m / (f.Alines * 9); }
        Console.WriteLine($"   bins 3..11 (DC/fixed pattern): {Dc(before):F1} dB -> {Dc(after):F1} dB after background subtraction");
        Console.WriteLine($"   background fringe: {(session.BackgroundFringe is { } b ? $"{b.Min()}..{b.Max()} (mean {b.Select(x => (double)x).Average():F1})" : "none")}");
        SaveGray(after.Intensity, after.Alines, after.Depth, 20, 90, Path.Combine(Out, "bscan_bgsub.png"));
    }

    // ---------------------------------------------------------------------------------------------- 3
    static void LiveEnFace(double amp)
    {
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        var s = Settings(ScanMode.Oct3D, amp, 1000, 100);
        s.LiveEnFace = true; s.LiveDepthStart = 20; s.LiveDepthEnd = 300;
        s.BackgroundSubtraction = false;
        LiveEnFaceFrame? last = null;
        session.LiveEnFaceChanged += f => last = f;
        session.Start(s);
        Thread.Sleep(9000);                       // ~4 volumes at 22 ms x 100
        session.Stop();
        if (last is null) { Console.WriteLine("   no live en-face frame"); return; }
        Console.WriteLine($"   {last.Rows}x{last.Cols}: volumes {last.Volume}, processed {last.Processed}, dropped {last.Dropped}, GPU {last.GpuMsPerFrame:F2} ms/B-scan");
        double min = last.Data.Min(), max = last.Data.Max(), mean = last.Data.Average();
        double sd = Math.Sqrt(last.Data.Select(v => (v - mean) * (v - mean)).Average());
        Console.WriteLine($"   en-face (mean dB over bins 20..300): {min:F1}..{max:F1}, mean {mean:F1}, sd {sd:F2}");
        SaveGray(last.Data, last.Rows, last.Cols, (float)(mean - 3 * sd), (float)(mean + 3 * sd), Path.Combine(Out, "enface_live_mean.png"), transpose: false);
        File.WriteAllBytes(Path.Combine(Out, "enface_live.f32"), last.Data.SelectMany(BitConverter.GetBytes).ToArray());
    }

    // ---------------------------------------------------------------------------------------------- 4
    static void SaveAndCompare(double amp)
    {
        var dir = Path.Combine(Out, "volume");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        var s = Settings(ScanMode.Oct3D, amp, 1000, 60);
        EnFaceData? ef = null;
        session.EnFaceChanged += e => ef = e;
        session.Start(s);
        Thread.Sleep(800);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var p = session.Save(new SaveOptions { Directory = dir, EnFaceDepthStart = 20, EnFaceDepthEnd = 300 });
        Console.WriteLine($"   saved {p.Saved}/{p.Total} B-scans in {sw.Elapsed.TotalSeconds:F1} s; files: {Directory.GetFiles(dir).Length}");
        session.Stop();
        if (ef is null) return;
        // recompute en-face offline from the files with the GPU and compare to what the save procedure produced
        var spec = SpectrumFile.Read(SpecPath);
        using var gpu = new GpuReconstructor(2048, 1000);
        gpu.SetCalibration(spec, true, true);
        double maxDiff = 0;
        var line = new float[1000];
        for (int i = 0; i < p.Total; i++)
        {
            var frame = File.ReadAllBytes(Path.Combine(dir, $"frame{i:D7}.SDOCT.dat"));
            gpu.Process(frame, null, enface: line, projection: EnFaceProjection.Mean, depthStart: 20, depthEnd: 300);
            for (int a = 0; a < 1000; a += 37) maxDiff = Math.Max(maxDiff, Math.Abs(Math.Clamp(line[a], 0, 255) - ef.Intensity[i * 1000 + a]));   // saved value is a rounded byte
        }
        Console.WriteLine($"   offline GPU en-face vs saved enface.u8: max |diff| {maxDiff:F2} dB (byte rounding <= 0.5)");
        var vals = ef.Intensity.Select(v => (float)v).ToArray();
        SaveGray(vals, ef.Rows, ef.Cols, vals.Min(), Math.Max(vals.Max(), vals.Min() + 1), Path.Combine(Out, "enface_saved.png"), transpose: false);
        // successive frames of a volume should differ (the beam moves in Y) - a stuck scanner gives identical frames
        var f0 = File.ReadAllBytes(Path.Combine(dir, "frame0000000.SDOCT.dat")); var f59 = File.ReadAllBytes(Path.Combine(dir, "frame0000059.SDOCT.dat"));
        double diff = 0; for (int i = 0; i < f0.Length; i += 13) diff += Math.Abs(f0[i] - f59[i]);
        Console.WriteLine($"   first vs last frame mean raw difference: {diff / (f0.Length / 13.0):F2} (non-zero = beam moved)");
    }

    // ---------------------------------------------------------------------------------------------- 5
    static void SpectrumCal()
    {
        using var src = new SpectrumFrameSource(new NiGalvoDriver(), new OctoplusCamera());
        byte[]? frame = null;
        using var ev = new ManualResetEventSlim();
        src.FrameReady += f => { frame = f; ev.Set(); };
        src.Start(50000, 20);
        ev.Wait(4000); Thread.Sleep(300);
        src.Stop();
        if (frame is null) { Console.WriteLine("   no frame"); return; }
        var known = SpectrumFile.Read(SpecPath);
        var r = SpectrumCalibrator.Analyze(frame, 1000, 2048, new SpectrumSettings { StartWavelengthNm = known[0], EndWavelengthNm = known[^1], PolynomialOrder = 3 });
        double sq = 0; int n = 0;
        for (int i = 100; i < 1948; i++) { double e = r.FullFitted[i] - known[i]; sq += e * e; n++; }
        Console.WriteLine($"   fringe row 0: {frame.Take(2048).Min()}..{frame.Take(2048).Max()}; phases SD mean {r.PhaseSd.Average():F3} rad, peaks {r.PeakCount}");
        Console.WriteLine($"   fitted spectrum vs existing .spectrum file: RMS {Math.Sqrt(sq / n):F2} nm (only meaningful with a mirror as sample)");
        Console.WriteLine($"   fitted {r.FullFitted[0]:F1}..{r.FullFitted[^1]:F1} nm, file {known[0]:F1}..{known[^1]:F1} nm");
    }

    // ---------------------------------------------------------------------------------------------- 6
    static void ExposureChange(double amp)
    {
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        var s = Settings(ScanMode.Oct3D, amp, 1000, 40);
        s.LiveEnFace = true;
        LiveEnFaceFrame? last = null;
        session.LiveEnFaceChanged += f => last = f;
        session.Start(s);
        Thread.Sleep(2500);
        session.UpdateExposure(10);
        Thread.Sleep(2500);
        Console.WriteLine($"   camera exposure now {session.CameraInfo?.ExposureTimeUs} us; live en-face still updating: processed {last?.Processed}");
        session.UpdateScan(new ScanSettings { Mode = ScanMode.Oct3D, BScanWidth = 500, BScansPerVolume = 30, AmplitudeX = amp, AmplitudeY = amp, GalvoDelayMs = 2, GalvoPhase = 350 });
        Thread.Sleep(2500);
        Console.WriteLine($"   after Apply scan (500 A-lines, 30 B-scans): image {last?.Rows}x{last?.Cols}, processed {last?.Processed}, GPU status {session.GpuStatus ?? "ok"}");
        session.Stop();
    }

    // ---------------------------------------------------------------------------------------------- helpers
    /// <summary>Save [row][col] data as grey PNG; for B-scans (A-line x depth) pass transpose = true so depth is vertical.</summary>
    static void SaveGray(float[] data, int rows, int cols, float min, float max, string path, bool transpose = true)
    {
        int w = transpose ? rows : cols, h = transpose ? cols : rows;
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        var buf = new byte[bd.Stride * h];
        float sc = max > min ? 255f / (max - min) : 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float v = transpose ? data[x * cols + y] : data[y * cols + x];
                byte g = (byte)Math.Clamp((v - min) * sc, 0, 255);
                int o = y * bd.Stride + x * 3; buf[o] = buf[o + 1] = buf[o + 2] = g;
            }
        System.Runtime.InteropServices.Marshal.Copy(buf, 0, bd.Scan0, buf.Length);
        bmp.UnlockBits(bd);
        bmp.Save(path, ImageFormat.Png);
    }
}
