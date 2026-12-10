using System.Globalization;

namespace SdOct.Core.Processing;

public static class BackgroundTools
{
    /// <summary>"Capture Background": per-pixel median over the A-lines of a frame (NI Median.vi), stored as U8.</summary>
    public static byte[] Capture(byte[] frame, int width, int alines)
    {
        var bg = new byte[width];
        var col = new double[alines];
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < alines; y++) col[y] = frame[y * width + x];
            Array.Sort(col);
            double med = alines % 2 == 1 ? col[alines / 2] : (col[alines / 2 - 1] + col[alines / 2]) / 2.0;
            bg[x] = (byte)Math.Clamp(Math.Round(med, MidpointRounding.ToEven), 0, 255);
        }
        return bg;
    }

    /// <summary>U8 frame -> I16 frame, optionally minus the stored background fringe.</summary>
    public static void ToInt16(byte[] frame, byte[]? background, int width, int alines, short[] dest)
    {
        if (background is null || background.Length != width)
        {
            for (int i = 0; i < alines * width; i++) dest[i] = frame[i];
            return;
        }
        for (int y = 0; y < alines; y++)
        {
            int o = y * width;
            for (int x = 0; x < width; x++) dest[o + x] = (short)(frame[o + x] - background[x]);
        }
    }
}

public static class PhaseTools
{
    /// <summary>NI "Unwrap Phase" for radians: removes jumps larger than pi.</summary>
    public static double[] Unwrap(ReadOnlySpan<double> phase)
    {
        var r = new double[phase.Length];
        if (phase.Length == 0) return r;
        double offset = 0;
        r[0] = phase[0];
        for (int i = 1; i < phase.Length; i++)
        {
            double d = phase[i] - phase[i - 1];
            if (d > Math.PI) offset -= 2 * Math.PI * Math.Ceiling((d - Math.PI) / (2 * Math.PI));
            else if (d < -Math.PI) offset += 2 * Math.PI * Math.Ceiling((-d - Math.PI) / (2 * Math.PI));
            r[i] = phase[i] + offset;
        }
        return r;
    }

    /// <summary>
    /// OCTLab "LV_FFT.vi": NI real FFT (unscaled, zero-padded/truncated to 2*size), first <paramref name="size"/> bins,
    /// magnitude (optionally 20*log10).
    /// </summary>
    public static double[] RealFftMagnitude(ReadOnlySpan<double> x, int size, bool decibel)
    {
        int n = size * 2;
        var re = new double[size];
        var im = new double[size];
        // direct DFT of the first <size> output bins (n is a few thousand at most for profile data)
        for (int k = 0; k < size; k++)
        {
            double sr = 0, si = 0;
            double w = -2 * Math.PI * k / n;
            for (int t = 0; t < x.Length && t < n; t++)
            {
                sr += x[t] * Math.Cos(w * t);
                si += x[t] * Math.Sin(w * t);
            }
            re[k] = sr; im[k] = si;
        }
        var mag = new double[size];
        for (int k = 0; k < size; k++)
        {
            double m = Math.Sqrt(re[k] * re[k] + im[k] * im[k]);
            mag[k] = decibel ? 20 * Math.Log10(m) : m;
        }
        return mag;
    }

    /// <summary>
    /// "LV_Phase_Profile_FFT.vi": unwrap the profile (optionally of profile1 - profile2), remove the best linear fit,
    /// FFT it in dB and drop the first <paramref name="fftPhaseOffset"/> bins. Returns false if the lengths differ.
    /// </summary>
    public static bool PhaseProfileFft(double[] profile1, double[] profile2, bool subtraction, int fftPhaseOffset, out double[] result)
    {
        result = Array.Empty<double>();
        if (profile1.Length != profile2.Length || profile1.Length < 2) return false;
        var u1 = Unwrap(profile1);
        double[] p = u1;
        if (subtraction)
        {
            var u2 = Unwrap(profile2);
            var d = new double[u1.Length];
            for (int i = 0; i < d.Length; i++) d[i] = u1[i] - u2[i];
            p = Unwrap(d);
        }
        var fit = LinearFit(p);
        var resid = new double[p.Length];
        for (int i = 0; i < p.Length; i++) resid[i] = p[i] - fit[i];
        var mag = RealFftMagnitude(resid, p.Length / 2, decibel: true);
        int off = Math.Clamp(fftPhaseOffset, 0, mag.Length);
        result = mag[off..];
        return true;
    }

    /// <summary>Sample standard deviation (NI "Std Deviation and Variance", sample weighting).</summary>
    public static double StdDev(ReadOnlySpan<double> x)
    {
        int n = x.Length;
        if (n < 2) return 0;
        double mean = 0; foreach (var v in x) mean += v; mean /= n;
        double s = 0; foreach (var v in x) s += (v - mean) * (v - mean);
        return Math.Sqrt(s / (n - 1));
    }

    /// <summary>Least-squares line through (index, y); returns the fitted values.</summary>
    public static double[] LinearFit(ReadOnlySpan<double> y)
    {
        int n = y.Length;
        var fit = new double[n];
        if (n == 0) return fit;
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int i = 0; i < n; i++) { sx += i; sy += y[i]; sxx += (double)i * i; sxy += i * y[i]; }
        double den = n * sxx - sx * sx;
        double slope = den == 0 ? 0 : (n * sxy - sx * sy) / den;
        double icpt = (sy - slope * sx) / n;
        for (int i = 0; i < n; i++) fit[i] = icpt + slope * i;
        return fit;
    }
}

public static class SpectrumFile
{
    /// <summary>Reads a ".spectrum" file: one wavelength (nm) per line.</summary>
    public static double[] Read(string path) =>
        File.ReadAllLines(path).Where(l => l.Trim().Length > 0)
            .Select(l => double.Parse(l.Trim().Split('\t', ' ', ',')[0], CultureInfo.InvariantCulture)).ToArray();

    /// <summary>Writes the LabVIEW layout: one wavelength per line, six decimals, CRLF (12 bytes per line for 100-999 nm).</summary>
    public static void Write(string path, double[] wavelengths) =>
        File.WriteAllText(path, string.Concat(wavelengths.Select(w => w.ToString("F6", CultureInfo.InvariantCulture) + "\r\n")), new System.Text.UTF8Encoding(false));
}
