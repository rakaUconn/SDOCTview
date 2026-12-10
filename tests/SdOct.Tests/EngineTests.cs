using SdOct.Core.Oct;
using Xunit;

namespace SdOct.Tests;

public class EngineTests
{
    static double[] LoadSpectrum() =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "20211028_regular_spectrum_150.spectrum"))
            .Where(l => l.Length > 0).Select(l => double.Parse(l, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

    [Fact]
    public void NormalEngine_FindsReflectorAtExpectedDepth()
    {
        var spec = LoadSpectrum();
        Assert.Equal(2048, spec.Length);
        const int Y = 64, X = 2048;
        double zMicron = 100;          // reflector depth
        var frame = new short[X * Y];
        for (int j = 0; j < Y; j++)
            for (int i = 0; i < X; i++)
                frame[j * X + i] = (short)(1000 + 500 * Math.Cos(2 * Math.PI * zMicron * 2 / (spec[i] / 1000.0)));
        var s = new EngineSettings { AlineCount = Y, RawAlineSize = X, Spectrum = spec, Hanning = true, Decibel = true };
        var eng = new OctEngine();
        var r = eng.Process(OctSystemType.Normal, s, frame);
        Assert.True(r.Status);
        Assert.Equal(1024, r.Depth);
        // expected FFT bin: round-trip depth 2z times delta-k (1/um)
        double dk = 1 / (spec[0] / 1000.0) - 1 / (spec[X - 1] / 1000.0);
        int expected = (int)Math.Round(2 * zMicron * dk);
        int peak = 5; double best = double.MinValue;
        for (int d = 5; d < r.Depth; d++) if (r.Intensity[d] > best) { best = r.Intensity[d]; peak = d; }
        Assert.InRange(peak, expected - 1, expected + 1);
    }

    [Fact]
    public void LinearKEngine_Runs()
    {
        const int Y = 32, X = 2048;
        var frame = new short[X * Y];
        for (int j = 0; j < Y; j++)
            for (int i = 0; i < X; i++) frame[j * X + i] = (short)(1000 + 500 * Math.Cos(2 * Math.PI * 100.0 * i / X));
        var s = new EngineSettings { AlineCount = Y, RawAlineSize = X };
        var r = new OctEngine().Process(OctSystemType.LinearK, s, frame);
        Assert.True(r.Status);
        int peak = 5; for (int d = 5; d < 1024; d++) if (r.Intensity[d] > r.Intensity[peak]) peak = d;
        Assert.InRange(peak, 99, 101);
    }

    [Fact]
    public void ImageProcessing_Modes_DoNotCrash()
    {
        var spec = LoadSpectrum();
        const int Y = 40, X = 2048;
        var rnd = new Random(1);
        var frame = new short[X * Y];
        for (int i = 0; i < frame.Length; i++) frame[i] = (short)rnd.Next(0, 255);
        foreach (var m in Enum.GetValues<ImageProcessing>())
        {
            var s = new EngineSettings { AlineCount = Y, RawAlineSize = X, Spectrum = spec, ImageProcessing = m,
                PhaseCorrection = m == ImageProcessing.Doppler, CalibrationDepthLevel = 10 };
            var r = new OctEngine().Process(OctSystemType.Normal, s, frame);
            Assert.True(r.Status, m.ToString());
        }
    }
}
