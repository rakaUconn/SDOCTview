using System.Runtime.InteropServices;
using System.Text;
using SdOct.Core.Acquisition;
using SdOct.Core.Hardware;
using SdOct.Core.Scan;

static class Native
{
    [DllImport("nicaiu.dll", CharSet = CharSet.Ansi)] public static extern int DAQmxGetSysDevNames(StringBuilder b, uint n);
    [DllImport("nicaiu.dll", CharSet = CharSet.Ansi)] public static extern int DAQmxGetDevProductType(string dev, StringBuilder b, uint n);
    [DllImport("imaq.dll", CharSet = CharSet.Ansi)] public static extern int imgInterfaceOpen(string name, out uint id);
    [DllImport("imaq.dll")] public static extern int imgClose(uint id, uint free);
}

static class Program
{
    static void Main(string[] args)
    {
        var sb = new StringBuilder(2048);
        Native.DAQmxGetSysDevNames(sb, (uint)sb.Capacity);
        Console.WriteLine($"DAQmx devices: {sb}");
        int r = Native.imgInterfaceOpen("img0", out var id);
        Console.WriteLine($"IMAQ img0: rc={r}");
        if (r == 0) Native.imgClose(id, 1);
        if (args.Contains("mirrorimg")) MirrorImgTest.Run(args[Array.IndexOf(args, "mirrorimg") + 1]); else if (args.Contains("mirrorfine"))MirrorFineTest.Run(); else if (args.Contains("mirrordisp"))MirrorDispTest.Run(); else if (args.Contains("tape"))TapeTest.Run(double.Parse(args.SkipWhile(a => a != "amp").Skip(1).FirstOrDefault() ?? "1")); else if (args.Contains("usaf")) UsafTest.Run(double.Parse(args.SkipWhile(a => a != "amp").Skip(1).FirstOrDefault() ?? "1")); else if (args.Contains("window")) WinTest.Run(); else if (args.Contains("dispersion")) Full.Dispersion(); else if (args.Contains("vendoroff")) Full.VendorOffline(); else if (args.Contains("vendor")) Full.Vendor(); else if (args.Contains("envelope")) Full.Envelope(); else if (args.Contains("sweep")) Full.Sweep(); else if (args.Contains("mirror")) Full.Mirror(double.Parse(args[Array.IndexOf(args, "mirror") + 1]), double.Parse(args[Array.IndexOf(args, "mirror") + 2])); else if (args.Contains("stress")) Stress(); else if (args.Contains("diag")) Diag(); else if (args.Contains("full")) Full.Run(args); else if (args.Contains("enface")) EnFace(); else if (args.Contains("spectrum")) SpectrumSource(); else if (args.Contains("save")) Save(); else if (args.Contains("run")) Run(double.Parse(args.SkipWhile(a => a != "amp").Skip(1).FirstOrDefault() ?? "1"));
    }

    static void Stress()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 15; i++)
        {
            using var src = new SdOct.Core.Spectrum.SpectrumFrameSource(new NiGalvoDriver(), new OctoplusCamera());
            src.Start(50000, 20);
            Thread.Sleep(80 + i * 20);
            src.Stop();
        }
        Console.WriteLine($"15 start/stop cycles of the spectrum source OK ({sw.Elapsed.TotalSeconds:F1} s)");
        sw.Restart();
        for (int i = 0; i < 10; i++)
        {
            using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
            session.Start(new OctSettings { SpectrumPath = Full.SpecPath, LiveEnFace = true, Scan = new ScanSettings { Mode = ScanMode.Oct3D, BScanWidth = 1000, BScansPerVolume = 20, AmplitudeX = 0.5, AmplitudeY = 0.5 } });
            Thread.Sleep(100 + i * 50);
            session.Stop();
        }
        Console.WriteLine($"10 start/stop cycles of the OCT session OK ({sw.Elapsed.TotalSeconds:F1} s)");
    }

    static void Diag()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sdoct_hw", "volume");
        var spec = SdOct.Core.Processing.SpectrumFile.Read(Full.SpecPath);
        var ef = File.ReadAllBytes(Path.Combine(dir, "enface.u8"));
        using var gpu = new SdOct.Core.Gpu.GpuReconstructor(2048, 1000);
        gpu.SetCalibration(spec, true, true);
        var eng = new SdOct.Core.Oct.OctEngine();
        var line = new float[1000];
        int shown = 0;
        for (int i = 0; i < 60 && shown < 8; i++)
        {
            var frame = File.ReadAllBytes(Path.Combine(dir, $"frame{i:D7}.SDOCT.dat"));
            gpu.Process(frame, null, enface: line, projection: SdOct.Core.Gpu.EnFaceProjection.Mean, depthStart: 20, depthEnd: 300);
            var i16 = new short[frame.Length]; for (int k = 0; k < i16.Length; k++) i16[k] = frame[k];
            var cpu = eng.Process(SdOct.Core.Oct.OctSystemType.Normal, new SdOct.Core.Oct.EngineSettings { AlineCount = 1000, RawAlineSize = 2048, Spectrum = spec }, i16);
            for (int a = 0; a < 1000 && shown < 8; a++)
            {
                double m = 0; for (int d = 20; d < 300; d++) m += cpu.Intensity[a * 1024 + d]; m /= 280;
                int saved = ef[i * 1000 + a];
                if (Math.Abs(line[a] - saved) > 1.0 && line[a] > -50)
                {
                    int nz = 0; for (int k = 0; k < 2048; k++) if (frame[a * 2048 + k] != 0) nz++;
                    Console.WriteLine($"frame {i} aline {a}: gpu {line[a]:F2}  cpu mean {m:F2}  saved byte {saved}  nonzero raw pixels {nz}");
                    shown++;
                }
            }
        }
        Console.WriteLine(shown == 0 ? "no differences > 1 dB where GPU value is valid" : "");
    }

    static void EnFace()
    {
        var spec = @"C:\SDOCT_Octoplus[2021] Folder\LABVIEW CODES
ew SDOCT codes [Octoplus] (2021)\subVIs11028_regular_spectrum_150.spectrum";
        var settings = new OctSettings
        {
            SpectrumPath = spec, ExposureTimeUs = 20, LiveEnFace = true,
            Scan = new ScanSettings { Mode = ScanMode.Oct3D, BScanWidth = 1000, BScansPerVolume = 100, AmplitudeX = 0.5, AmplitudeY = 0.5, GalvoDelayMs = 2, GalvoPhase = 350 },
        };
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        LiveEnFaceFrame? last = null; int bs = 0;
        session.Error += e => Console.WriteLine("ERROR: " + e.Message);
        session.LiveEnFaceChanged += f => last = f;
        session.FrameReady += f => bs++;
        try
        {
            session.Start(settings);
            Thread.Sleep(7000);
            Console.WriteLine($"acquired {session.AcquiredFrames}, B-scan display frames {bs}, GPU status: {session.GpuStatus ?? "ok"}");
            if (last is not null) Console.WriteLine($"live en-face {last.Rows}x{last.Cols}: volumes {last.Volume}, processed {last.Processed}, dropped {last.Dropped}, GPU {last.GpuMsPerFrame:F2} ms/B-scan, data {last.Data.Min():F1}..{last.Data.Max():F1}");
            else Console.WriteLine("no live en-face frame");
        }
        catch (Exception ex) { Console.WriteLine("FAILED: " + ex.Message); }
        finally { session.Stop(); Console.WriteLine("Stopped."); }
    }

    static void SpectrumSource()
    {
        using var src = new SdOct.Core.Spectrum.SpectrumFrameSource(new NiGalvoDriver(), new OctoplusCamera());
        int n = 0; byte[]? last = null;
        src.Error += e => Console.WriteLine("ERROR: " + e.Message);
        src.FrameReady += f => { last = f; n++; };
        try
        {
            src.Start(20000, 100);
            Console.WriteLine($"Spectrum source started: line period {src.CameraInfo!.LinePeriodUs} us");
            Thread.Sleep(3000);
            Console.WriteLine($"acquired {src.Acquired}, delivered {n}; last frame max {(last is null ? -1 : last.Max())}");
        }
        catch (Exception ex) { Console.WriteLine("FAILED: " + ex.Message); }
        finally { src.Stop(); Console.WriteLine("Stopped."); }
    }

    static void Save()
    {
        var spec = @"C:\SDOCT_Octoplus[2021] Folder\LABVIEW CODES
ew SDOCT codes [Octoplus] (2021)\subVIs11028_regular_spectrum_150.spectrum";
        var dir = Path.Combine(Path.GetTempPath(), "sdoct_hw_save");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        var settings = new OctSettings
        {
            SpectrumPath = spec, ExposureTimeUs = 20,
            Scan = new ScanSettings { Mode = ScanMode.Oct3D, BScanWidth = 1000, BScansPerVolume = 5, AmplitudeX = 0.5, AmplitudeY = 0.5, GalvoDelayMs = 2, GalvoPhase = 350 },
        };
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        session.Error += e => Console.WriteLine("ERROR: " + e.Message);
        try
        {
            session.Start(settings);
            Thread.Sleep(1500);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var p = session.Save(new SaveOptions { Directory = dir });
            Console.WriteLine($"Save: acquired {p.Acquired}/{p.Total}, saved {p.Saved} in {sw.Elapsed.TotalSeconds:F1}s");
            foreach (var f in Directory.GetFiles(dir)) Console.WriteLine($"  {Path.GetFileName(f)}  {new FileInfo(f).Length} bytes");
            Thread.Sleep(2000);
            Console.WriteLine($"Live mode restarted: acquired {session.AcquiredFrames}");
        }
        catch (Exception ex) { Console.WriteLine("FAILED: " + ex.Message); }
        finally { session.Stop(); Console.WriteLine("Stopped."); }
    }

    static void Run(double amp)
    {
        var spec = @"C:\SDOCT_Octoplus[2021] Folder\LABVIEW CODES\new SDOCT codes [Octoplus] (2021)\subVIs\20211028_regular_spectrum_150.spectrum";
        var settings = new OctSettings
        {
            SpectrumPath = spec,
            Scan = new ScanSettings { BScanWidth = 1000, CameraSpeedHz = 50000, AmplitudeX = amp, GalvoDelayMs = 2, GalvoPhase = 350 },
            ExposureTimeUs = 20,
        };
        using var session = new OctSession(new NiGalvoDriver(), new OctoplusCamera());
        int n = 0; var sw = System.Diagnostics.Stopwatch.StartNew(); FrameResult? last = null;
        session.Error += e => Console.WriteLine("ERROR: " + e.Message);
        session.FrameReady += f => { last = f; n++; };
        try
        {
            session.Start(settings);
            Console.WriteLine($"Started. B-scan period {session.Plan!.BScanPeriodMs} ms, samples/cycle {session.Plan.SamplesPerCycle}, clk {session.Plan.SampleClockRate} Hz, ctr {session.Plan.CounterFrequencyHz} Hz");
            var c = session.CameraInfo!;
            Console.WriteLine($"Camera: line period {c.LinePeriodUs} us, exposure {c.ExposureTimeUs} us, sync '{c.TriggerMode.Trim()}', mode {c.OutputMode}, buffers {c.NumberOfBuffers}");
            Thread.Sleep(5000);
            Console.WriteLine($"Acquired {session.AcquiredFrames}, dropped {session.DroppedFrames}");
            Console.WriteLine($"Frames processed in {sw.Elapsed.TotalSeconds:F1}s: {n} ({n / sw.Elapsed.TotalSeconds:F1}/s)");
            if (last is { EngineOk: true })
            {
                int peak = 10;
                for (int d = 10; d < last.Depth; d++) if (last.Intensity[500 * last.Depth + d] > last.Intensity[500 * last.Depth + peak]) peak = d;
                Console.WriteLine($"Last B-scan {last.Alines}x{last.Depth}: intensity {last.Intensity.Min():F1}..{last.Intensity.Max():F1} dB, A-line 500 peak at depth bin {peak}; raw {last.Raw.Min()}..{last.Raw.Max()}");
            }
            else Console.WriteLine("no processed frame");
        }
        catch (Exception ex) { Console.WriteLine("FAILED: " + ex.Message); }
        finally { session.Stop(); Console.WriteLine("Stopped."); }
    }
}
