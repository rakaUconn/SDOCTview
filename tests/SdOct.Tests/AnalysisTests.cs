using SdOct.Core.Acquisition;
using SdOct.Core.Hardware;
using SdOct.Core.Processing;
using SdOct.Core.Scan;
using Xunit;

namespace SdOct.Tests;

public class AnalysisTests
{
    [Fact]
    public void PhaseProfileFft_PeaksAtVibrationFrequency()
    {
        const int n = 256;
        var p = new double[n];
        for (int i = 0; i < n; i++) p[i] = 0.5 * Math.Sin(2 * Math.PI * 16 * i / n) + 0.01 * i;   // 16 cycles + drift
        Assert.True(PhaseTools.PhaseProfileFft(p, p, false, 2, out var fft));
        Assert.Equal(n / 2 - 2, fft.Length);
        int peak = 0; for (int i = 1; i < fft.Length; i++) if (fft[i] > fft[peak]) peak = i;
        Assert.InRange(peak + 2, 15, 17);     // 16 cycles over 256 samples with a 2*128 point FFT -> bin 16
    }

    [Fact]
    public void PhaseProfileFft_RejectsMismatchedLengths() =>
        Assert.False(PhaseTools.PhaseProfileFft(new double[10], new double[9], false, 2, out _));

    [Fact]
    public void OceEnFace_FindsSurfaceAndPhaseExcursion()
    {
        const int a = 64, d = 512;
        var inten = new float[a * d]; var ph = new float[a * d];
        for (int j = 0; j < a; j++)
        {
            inten[j * d + 200] = 90;
            ph[j * d + 200] = (float)(Math.Sin(j * 0.2) * 2);   // oscillation at the surface depth
        }
        OceEnFace.Analyze(inten, ph, a, d, 10, 50, 50, 400, out var i8, out var min);
        Assert.Equal(90, i8);
        Assert.True(min < -0.5);
    }

    [Fact]
    public void Save_3DOce_BuildsEnFaceImages()
    {
        var spec = SpectrumFile.Read(Path.Combine(AppContext.BaseDirectory, "20211028_regular_spectrum_150.spectrum"));
        var dir = Path.Combine(Path.GetTempPath(), "sdoct_oce_" + Guid.NewGuid().ToString("N"));
        using var session = new OctSession(new SimulatedGalvoDriver(), new SimulatedCamera(spec));
        var s = new OctSettings
        {
            SpectrumPath = Path.Combine(AppContext.BaseDirectory, "20211028_regular_spectrum_150.spectrum"),
            Scan = new ScanSettings { Mode = ScanMode.Oce3D, BScanWidth = 120, Oce3DXPoints = 3, Oce3DYPoints = 2, AmplitudeX = 1, AmplitudeY = 1 },
        };
        EnFaceData? last = null;
        session.EnFaceChanged += e => last = e;
        session.Start(s);
        var p = session.Save(new SaveOptions { Directory = dir, OceCursorA = 10, OceCursorB = 100 });
        Assert.Equal(6, p.Acquired);
        Assert.NotNull(last);
        Assert.True(last!.IsOce);
        Assert.Equal(2, last.Rows); Assert.Equal(3, last.Cols);
        Assert.Equal(6, last.Completed);
        Assert.True(File.Exists(Path.Combine(dir, "enface_phase.f64")));
        Directory.Delete(dir, true);
    }
}
