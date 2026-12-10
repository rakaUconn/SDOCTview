using SdOct.Core.Gpu;
using SdOct.Core.Oct;
using SdOct.Core.Processing;
using Xunit;
using Xunit.Abstractions;

namespace SdOct.Tests;

public class VendorTests
{
    readonly ITestOutputHelper _out;
    public VendorTests(ITestOutputHelper o) => _out = o;
    static string F(string n) => Path.Combine(AppContext.BaseDirectory, n);

    [Fact]
    public void ParsesVendorPixelMapAndReport()
    {
        var m = VendorCalibration.Load(F("calibration_C-00403_111317.txt"));
        Assert.Equal(VendorCalibrationKind.PixelMap, m.Kind);
        Assert.Equal(2048, m.PixelMap.Length);
        Assert.Equal(2.0, m.PixelMap[0], 6); Assert.Equal(2040.0, m.PixelMap[^1], 6);
        Assert.Equal("C-00403", m.SerialNumber);

        var p = VendorCalibration.Load(F("C-02233 Calibration Report.docx"));
        Assert.Equal(VendorCalibrationKind.WavelengthPolynomial, p.Kind);
        Assert.Equal(new[] { 446.121, 0.149093, 8.06851E-06, -3.39182E-09 }, p.Coefficients);
        Assert.Equal("C-02233", p.SerialNumber);
        var w = p.WavelengthPerPixel(2048);
        Assert.InRange(w[0], 446, 447); Assert.InRange(w[2047], 755, 757);
        Assert.True(w.Zip(w.Skip(1), (a, b) => b > a).All(x => x));
    }

    // synthetic mirror fringe, linear in k for a given pixel map: sample j of the k-linear data is cos(2 pi f j / n)
    static byte[] FringeForMap(double[] map, int alines, int n, double cycles)
    {
        var f = new byte[alines * n];
        for (int a = 0; a < alines; a++)
            for (int px = 0; px < n; px++)
            {
                // find the k-sample index j whose pixel position is px (inverse of the monotone map), fringe phase = 2 pi cycles j / n
                int lo = 0, hi = n - 1;
                while (lo < hi - 1) { int mid = (lo + hi) / 2; if (map[mid] <= px) lo = mid; else hi = mid; }
                double j = lo + (map[hi] != map[lo] ? (px - map[lo]) / (map[hi] - map[lo]) : 0);
                f[a * n + px] = (byte)Math.Clamp(120 + 80 * Math.Cos(2 * Math.PI * cycles * j / n + 0.7), 0, 255);
            }
        return f;
    }

    [Fact]
    public void PixelMap_CpuAndGpu_FindTheMirror_AndAgree()
    {
        var map = VendorCalibration.Load(F("calibration_C-00403_111317.txt")).PixelMap;
        const int Y = 40, N = 2048; const double cycles = 150;       // 150 fringe cycles over the k range -> FFT bin 150
        var frame = FringeForMap(map, Y, N, cycles);
        var i16 = new short[frame.Length]; for (int i = 0; i < i16.Length; i++) i16[i] = frame[i];
        var cpu = new OctEngine().Process(OctSystemType.Normal,
            new EngineSettings { AlineCount = Y, RawAlineSize = N, PixelMap = map, Hanning = true, Decibel = true }, i16);
        Assert.True(cpu.Status);
        int peak = 5; for (int d = 5; d < 1024; d++) if (cpu.Intensity[d] > cpu.Intensity[peak]) peak = d;
        Assert.InRange(peak, 149, 151);

        if (!GpuReconstructor.IsAvailable) return;
        using var g = new GpuReconstructor(N, Y);
        g.SetPixelMap(map, true, true);
        var gi = new float[Y * 1024]; g.Process(frame, gi);
        double sum = 0; int cnt = 0;
        for (int i = 0; i < gi.Length; i++) if (i % 1024 > 2) { sum += Math.Abs(gi[i] - cpu.Intensity[i]); cnt++; }
        _out.WriteLine($"GPU vs CPU pixel-map path: mean |diff| {sum / cnt:F5} dB");
        Assert.True(sum / cnt < 0.05);
    }

    [Fact]
    public void Polynomial_AndPixelMap_AreDifferentUnits_ButSameKindOfTable()
    {
        // report C-02233 and map C-00403 are different spectrometers: the implied pixel positions differ a lot
        var poly = VendorCalibration.Load(F("C-02233 Calibration Report.docx"));
        var implied = VendorCalibration.PixelMapFromWavelengths(poly.WavelengthPerPixel(2048));
        var file = VendorCalibration.Load(F("calibration_C-00403_111317.txt")).PixelMap;
        double max = 0; for (int j = 0; j < 2048; j++) max = Math.Max(max, Math.Abs(implied[j] - file[j]));
        _out.WriteLine($"max difference between the C-02233 polynomial table and the C-00403 file: {max:F0} pixels");
        Assert.True(max > 50);
    }
}
