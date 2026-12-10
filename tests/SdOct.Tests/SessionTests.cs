using SdOct.Core.Acquisition;
using SdOct.Core.Hardware;
using SdOct.Core.Scan;
using Xunit;

namespace SdOct.Tests;

public class SessionTests
{
    static OctSettings Settings()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "20211028_regular_spectrum_150.spectrum");
        return new OctSettings
        {
            SpectrumPath = path,
            Scan = new ScanSettings { BScanWidth = 200, CameraSpeedHz = 50000, Mode = ScanMode.Oct2D, AmplitudeX = 2 },
        };
    }

    [Fact]
    public void Live_ProducesProcessedBScans()
    {
        var spec = SdOct.Core.Processing.SpectrumFile.Read(Settings().SpectrumPath);
        using var session = new OctSession(new SimulatedGalvoDriver(), new SimulatedCamera(spec));
        FrameResult? got = null;
        using var ev = new ManualResetEventSlim();
        session.FrameReady += f => { if (f.EngineOk) { got = f; ev.Set(); } };
        session.Start(Settings());
        Assert.True(ev.Wait(5000), "no frame processed");
        session.Stop();
        Assert.Equal(200, got!.Alines);
        Assert.Equal(1024, got.Depth);
        Assert.Equal(200 * 1024, got.Intensity.Length);
    }

    [Fact]
    public void Save_WritesFramesAndConfig()
    {
        var spec = SdOct.Core.Processing.SpectrumFile.Read(Settings().SpectrumPath);
        var dir = Path.Combine(Path.GetTempPath(), "sdoct_save_" + Guid.NewGuid().ToString("N"));
        using var session = new OctSession(new SimulatedGalvoDriver(), new SimulatedCamera(spec));
        var s = Settings();
        s.Scan.Mode = ScanMode.Oct3D; s.Scan.BScansPerVolume = 4; s.Scan.AmplitudeY = 1;
        session.Start(s);
        var p = session.Save(new SaveOptions { Directory = dir });
        Assert.Equal(4, p.Acquired);
        Assert.Equal(4, Directory.GetFiles(dir, "frame*.SDOCT.dat").Length);
        Assert.Equal(200 * 2048, new FileInfo(Path.Combine(dir, "frame0000000.SDOCT.dat")).Length);
        Assert.True(File.Exists(Path.Combine(dir, "imaq.cfg")));
        Assert.True(File.Exists(Path.Combine(dir, "enface.u8")));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void ScanPlanner_DefaultsMatchLabVIEWRun()
    {
        // Galvo_Init defaults in the diagram: 50 kHz camera, 1000 A-lines, 2 ms delay -> B scan period 22 ms,
        // sample clock 250 kHz (values stored in the VI's indicators "B Scan Period (ms)=22" is for delay 2;
        // "SampClk.Rate=250000"/"5.5 ms" were recorded for other settings).
        var plan = ScanPlanner.Plan(new ScanSettings { BScanWidth = 1000, CameraSpeedHz = 50000, GalvoDelayMs = 2 });
        Assert.Equal(22.0, plan.BScanPeriodMs, 6);
        Assert.Equal(1100, plan.SamplesPerCycle);
    }
}
