using System.Text.Json;
using SdOct.Core.Scan;
using Xunit;

namespace SdOct.Tests;

public class GalvoTests
{
    [Fact]
    public void Waveform2D_MatchesLabVIEW()
    {
        // Reference values read from "Waveform Generation 2D OCT Angles.vi" run in LabVIEW 2026:
        // period 10 ms, 20 samples, amplitude 2, phase 90, offset 0.5, tilt 30, 2 repetitions.
        var w = GalvoWaveforms.Generate2D(10, 20, 2, 2, 90, 0.5, 30);
        Assert.Equal(40, w.Length);
        Assert.Equal(5e-4, w.Dt, 12);
        double[] c0 = { -1.38312578201294E-3, -9.25436615943909E-2, -0.18370425701141, -0.27486479282379, double.NaN, 1.36602544784546, 1.27486479282379 };
        double[] c1 = { 0.28947371244431, 0.34210526943207, 0.39473682641983, 0.44736844301224, double.NaN, -0.5, -0.44736841320992 };
        for (int i = 0; i < c0.Length; i++)
        {
            if (double.IsNaN(c0[i])) { Assert.True(float.IsNaN(w.Ch0[i])); Assert.True(float.IsNaN(w.Ch1[i])); continue; }
            Assert.Equal(c0[i], w.Ch0[i], 6);
            Assert.Equal(c1[i], w.Ch1[i], 6);
        }
    }

    [Fact]
    public void Waveform3D_MatchesLabVIEW()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ref_wfv3.json")));
        var r0 = doc.RootElement.GetProperty("ch0").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        var r1 = doc.RootElement.GetProperty("ch1").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        // period 10, 40 samples, A1=2 A2=4, phase 90/180, offsets .25/-.5, tilt 30, cycles 3, reps 2, volumes 2
        var w = GalvoWaveforms.Generate3D(10, 40, cycles: 3, repetitions: 2, volumes: 2, 2, 4, 90, 180, 0.25, -0.5, 30);
        Assert.Equal(r0.Length, w.Length);
        for (int i = 0; i < r0.Length; i++)
        {
            Assert.True(Math.Abs(r0[i] - w.Ch0[i]) < 2e-6, $"ch0[{i}] {r0[i]} vs {w.Ch0[i]}");
            Assert.True(Math.Abs(r1[i] - w.Ch1[i]) < 2e-6, $"ch1[{i}] {r1[i]} vs {w.Ch1[i]}");
        }
    }
}
