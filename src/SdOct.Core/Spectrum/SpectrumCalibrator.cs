using System.Numerics;
using SdOct.Core.Oct;
using SdOct.Core.Processing;

namespace SdOct.Core.Spectrum;

public sealed class SpectrumSettings
{
    /// <summary>Wavelength (nm) of the first / last spectrometer pixel ("start wavelength" / "end wavelength").</summary>
    public double StartWavelengthNm { get; set; } = 720;
    public double EndWavelengthNm { get; set; } = 890;
    /// <summary>"spectrum start index": first pixel used.</summary>
    public int StartIndex { get; set; } = 0;
    /// <summary>
    /// End (exclusive) of the pixel range used; the start/end wavelengths are mapped onto [StartIndex, EndIndex).
    /// 0 = up to the end of the line. Use <see cref="SpectrumCalibrator.DetectIlluminatedRange"/> when the source does not cover the whole sensor.
    /// </summary>
    public int EndIndex { get; set; } = 0;
    /// <summary>
    /// Robust phase: unwrap outward from the strongest pixel only where the averaged analytic amplitude exceeds
    /// <see cref="AmplitudeFraction"/> of its maximum, fit a smooth polynomial to that phase and extend it to the pixel range.
    /// false = the VI's plain unwrap over the whole range (breaks down at weak edges).
    /// </summary>
    public bool RobustPhase { get; set; } = true;
    /// <summary>
    /// true (default): the start/end wavelengths belong to the first / last pixel of [StartIndex, EndIndex) (normally the whole sensor,
    /// as in the earlier .spectrum files) and the measured phase only determines the smooth non-linearity of the pixel -> wavelength curve
    /// (wavelength = linear + u(1-u)(c1 + c2 u + ...), fitted where the fringe is strong). false: the VI's scaling, phase range -> wavelength range.
    /// </summary>
    public bool PinEndsToRange { get; set; } = true;
    public double AmplitudeFraction { get; set; } = 0.25;
    public int PhaseFitOrder { get; set; } = 4;
    public int PolynomialOrder { get; set; } = 3;
    /// <summary>Fit region (pixel indices, the two cursors of the "final spectrum in wavelengths" graph); null = whole range.</summary>
    public int? CursorA { get; set; }
    public int? CursorB { get; set; }
    /// <summary>Bins around DC removed by the Hilbert filter (the VI builds a 10-bin gap).</summary>
    public int DcBins { get; set; } = 10;
    /// <summary>Peak-selection threshold ("spectrum threshold").</summary>
    public int PeakThreshold { get; set; } = 0;
    public int RowIndex1 { get; set; } = 0;
    public int RowIndex2 { get; set; } = 0;
}

public sealed class SpectrumResult
{
    public int RawSize, Alines, StartIndex, EndIndex, FitStart, FitEnd;
    public double[] AveragedRaw = Array.Empty<double>();
    public Complex[] AveragedAnalytic = Array.Empty<Complex>();
    /// <summary>Unwrapped phase of the averaged analytic signal (pixels StartIndex...).</summary>
    public double[] UnwrappedPhase = Array.Empty<double>();
    /// <summary>Wavelength (nm) derived pixel by pixel from the phase ("spectrum").</summary>
    public double[] Spectrum = Array.Empty<double>();
    /// <summary>Polynomial fit of the spectrum over the full pixel range ("Full fitted spectrum").</summary>
    /// <summary>Polynomial fit evaluated at every pixel (length RawSize) - the file the OCT program reads.</summary>
    public double[] FullFitted = Array.Empty<double>();
    /// <summary>Phase-derived wavelengths inside the pixel range, the polynomial fit outside (length RawSize).</summary>
    public double[] RegularFull = Array.Empty<double>();
    /// <summary>Fit inside the cursor region, constant outside ("Final StepWise Spectrum"), length RawSize.</summary>
    public double[] StepWise = Array.Empty<double>();
    public double[] PolynomialCoefficients = Array.Empty<double>();
    /// <summary>Coefficients c1.. of the pinned model (nm) and their A-line-to-A-line standard deviation; null for the plain VI scaling.</summary>
    public double[]? ModelCoefficients, ModelCoefficientSpread;
    /// <summary>Standard deviation of the linear-fit residual of each A-line's analytic phase ("Phases SD").</summary>
    public double[] PhaseSd = Array.Empty<double>();
    /// <summary>Per-A-line unwrapped analytic phases (kept for the selected rows only).</summary>
    public double[]? Phases1, Phases2;
    // peak selection
    public int PeakCount;
    public double[] PeakPhases = Array.Empty<double>();
    public double[] PeakPhaseFit = Array.Empty<double>();
    public double PeakPhaseStdDev;
}

/// <summary>
/// Port of the calibration core of Spectrum_Analyzer_U8[OctoPlus].vi: the mirror fringe of every A-line is converted to an
/// analytic signal (FFT, keep a band of bins, inverse FFT), the phases are averaged coherently, unwrapped and scaled so that
/// they map linearly onto wavenumber between the given start/end wavelengths. A polynomial fit gives the smooth spectrum.
/// </summary>
public static class SpectrumCalibrator
{
    /// <summary>
    /// Pixel range [start, end) that receives light: where the A-line-averaged raw signal exceeds <paramref name="fraction"/> of its
    /// maximum (after light smoothing), widened by <paramref name="margin"/> pixels. Falls back to the whole line.
    /// </summary>
    public static (int start, int end) DetectIlluminatedRange(byte[] frame, int alines, int rawSize, double fraction = 0.1, int margin = 8)
    {
        var mean = new double[rawSize];
        for (int j = 0; j < alines; j++) for (int i = 0; i < rawSize; i++) mean[i] += frame[j * rawSize + i];
        for (int i = 0; i < rawSize; i++) mean[i] /= alines;
        var sm = new double[rawSize];
        for (int i = 0; i < rawSize; i++)
        {
            double acc = 0; int c = 0;
            for (int k = Math.Max(0, i - 8); k <= Math.Min(rawSize - 1, i + 8); k++) { acc += mean[k]; c++; }
            sm[i] = acc / c;
        }
        double max = sm.Max();
        if (max <= 0.5) return (0, rawSize);
        int lo = 0, hi = rawSize - 1;
        while (lo < rawSize && sm[lo] < fraction * max) lo++;
        while (hi > lo && sm[hi] < fraction * max) hi--;
        lo = Math.Max(0, lo - margin); hi = Math.Min(rawSize, hi + 1 + margin);
        return hi - lo < 64 ? (0, rawSize) : (lo, hi);
    }

    /// <summary>The "Filter" array the VI builds: n/2 zeros, n/2-dc ones, dc zeros (keeps the upper half of the FFT bins).</summary>
    public static Complex[] BuildFilter(int n, int dcBins)
    {
        var f = new Complex[n];
        int half = n / 2;
        int ones = Math.Max(half - dcBins, 0);
        for (int k = half; k < half + ones && k < n; k++) f[k] = Complex.One;
        return f;
    }

    public static SpectrumResult Analyze(byte[] frame, int alines, int rawSize, SpectrumSettings s, SpectrumResult? previousForFix = null)
    {
        int n = rawSize, start = Math.Clamp(s.StartIndex, 0, n - 2);
        int end = s.EndIndex > start + 8 ? Math.Min(s.EndIndex, n) : n;
        int len = end - start;
        var filter = BuildFilter(n, s.DcBins);
        var sum = new Complex[n];
        var avgRaw = new double[n];
        var sd = new double[alines];
        var buf = new Complex[n];
        var xs = new double[len];
        for (int i = 0; i < len; i++) xs[i] = start + i;
        double[]? ph1 = null, ph2 = null;
        var lines = new Complex[alines][];
        int r1 = Math.Clamp(s.RowIndex1, 0, alines - 1), r2 = Math.Clamp(s.RowIndex2, 0, alines - 1);

        for (int j = 0; j < alines; j++)
        {
            for (int i = 0; i < n; i++) { double v = frame[j * n + i]; buf[i] = v; avgRaw[i] += v; }
            var f = ComplexFft.Forward(buf);
            for (int i = 0; i < n; i++) f[i] *= filter[i];
            var z = ComplexFft.Inverse(f);
            for (int i = 0; i < n; i++) sum[i] += z[i];
            lines[j] = z.AsSpan(start, len).ToArray();

            var ph = new double[len];
            for (int i = 0; i < len; i++) ph[i] = Math.Atan2(z[start + i].Imaginary, z[start + i].Real);
            var un = PhaseTools.Unwrap(ph);
            var fit = PhaseTools.LinearFit(un);
            var res = new double[len];
            for (int i = 0; i < len; i++) res[i] = un[i] - fit[i];
            sd[j] = PhaseTools.StdDev(res);
            if (j == r1) ph1 = un;
            if (j == r2) ph2 = un;
        }
        for (int i = 0; i < n; i++) { avgRaw[i] /= alines; sum[i] /= alines; }

        var sub = new double[len];
        for (int i = 0; i < len; i++) sub[i] = Math.Atan2(sum[start + i].Imaginary, sum[start + i].Real);
        double[] phase;
        double[] measured;
        if (s.RobustPhase)
        {
            var amp = new double[len];
            for (int i = 0; i < len; i++)
            {
                double acc = 0; int c = 0;     // light smoothing of |analytic|
                for (int k = Math.Max(0, i - 4); k <= Math.Min(len - 1, i + 4); k++) { acc += sum[start + k].Magnitude; c++; }
                amp[i] = acc / c;
            }
            int imax = 0; for (int i = 1; i < len; i++) if (amp[i] > amp[imax]) imax = i;
            double thr = s.AmplitudeFraction * amp[imax];
            int lo = imax, hi = imax;
            while (lo > 0 && amp[lo - 1] >= thr) lo--;
            while (hi < len - 1 && amp[hi + 1] >= thr) hi++;
            measured = new double[len];
            Array.Fill(measured, double.NaN);
            measured[imax] = sub[imax];
            for (int i = imax + 1; i <= hi; i++) measured[i] = Unwrap1(measured[i - 1], sub[i]);
            for (int i = imax - 1; i >= lo; i--) measured[i] = Unwrap1(measured[i + 1], sub[i]);
            int m = hi - lo + 1;
            var xw = new double[m]; var yw = new double[m];
            for (int i = 0; i < m; i++) { xw[i] = lo + i; yw[i] = measured[lo + i]; }
            var pc = PolynomialFit(xw, yw, Math.Clamp(s.PhaseFitOrder, 1, 8));
            phase = new double[len];
            for (int i = 0; i < len; i++) phase[i] = PolyEval(pc, i);
        }
        else
        {
            phase = PhaseTools.Unwrap(sub);
            measured = phase;
        }

        // scale phase to [-1, 1], map linearly onto wavenumber [kEnd, kStart], wavelength = 2*pi/k
        double min = phase.Min(), max = phase.Max();
        double off = (max + min) / 2, scale = (max - min) / 2;
        double kS = 2 * Math.PI / s.StartWavelengthNm, kE = 2 * Math.PI / s.EndWavelengthNm;
        double[]? modelCoefficients = null, modelSpread = null;
        var spectrum = new double[len];
        for (int i = 0; i < len; i++)
        {
            double p = scale > 0 ? (phase[i] - off) / scale : 0;
            double k = (p + 1) * (kS - kE) / 2 + kE;
            spectrum[i] = 2 * Math.PI / k;
        }
        if (s.RobustPhase && s.PinEndsToRange)
        {
            // smooth model pinned at both ends; fitted to the phase where |analytic| is large
            var w = new double[len];
            for (int i = 0; i < len; i++) w[i] = double.IsFinite(measured[i]) ? Math.Abs(sum[start + i].Magnitude) : 0;
            int nc = Math.Clamp(s.PolynomialOrder - 1, 0, 4);
            // fit every (fourth) A-line separately and take the median: the curvature of the pixel -> wavelength curve is the same for all of
            // them, while their phase offsets / slopes (path length, vibration) differ - the coherent sum above blurs that
            var perLine = new List<double[]>();
            int imax2 = 0; for (int i = 1; i < len; i++) if (w[i] > w[imax2]) imax2 = i;
            for (int j = 0; j < alines; j += 4)
            {
                var z = lines[j];
                var meas = new double[len]; Array.Fill(meas, double.NaN);
                var wj = new double[len];
                // unwrap outward from the strongest pixel inside the window found above
                int lo2 = imax2, hi2 = imax2;
                while (lo2 > 0 && double.IsFinite(measured[lo2 - 1])) lo2--;
                while (hi2 < len - 1 && double.IsFinite(measured[hi2 + 1])) hi2++;
                meas[imax2] = Math.Atan2(z[imax2].Imaginary, z[imax2].Real);
                for (int i = imax2 + 1; i <= hi2; i++) meas[i] = Unwrap1(meas[i - 1], Math.Atan2(z[i].Imaginary, z[i].Real));
                for (int i = imax2 - 1; i >= lo2; i--) meas[i] = Unwrap1(meas[i + 1], Math.Atan2(z[i].Imaginary, z[i].Real));
                for (int i = lo2; i <= hi2; i++) wj[i] = z[i].Magnitude;
                perLine.Add(FitPinnedModel(meas, wj, s.StartWavelengthNm, s.EndWavelengthNm, nc));
            }
            var cm = new double[nc];
            for (int m = 0; m < nc; m++) cm[m] = perLine.Select(c => c[m]).OrderBy(v => v).ElementAt(perLine.Count / 2);
            double[] cmSd = new double[nc];
            for (int m = 0; m < nc; m++) { var v = perLine.Select(c => c[m]).ToArray(); cmSd[m] = PhaseTools.StdDev(v); }
            modelSpread = cmSd;
            for (int i = 0; i < len; i++) spectrum[i] = ModelWavelength(i / (double)(len - 1), s.StartWavelengthNm, s.EndWavelengthNm, cm);
            modelCoefficients = cm;
        }
        // "Fix spectrum?": keep using the previously derived spectrum
        if (previousForFix is { Spectrum.Length: > 0 } prev && prev.Spectrum.Length == len) spectrum = prev.Spectrum;

        // fit region = the two cursors
        int a = s.CursorA ?? start, b = s.CursorB ?? end;
        int fitStart = Math.Clamp(Math.Min(a, b), start, end - 2), fitEnd = Math.Clamp(Math.Max(a, b), fitStart + 2, end);
        int order = Math.Clamp(s.PolynomialOrder, 1, 12);
        int cnt = fitEnd - fitStart;
        var xr = new double[cnt]; var yr = new double[cnt];
        for (int i = 0; i < cnt; i++) { xr[i] = fitStart + i; yr[i] = spectrum[fitStart - start + i]; }
        var coef = PolynomialFit(xr, yr, order);
        var full = new double[n];
        for (int i = 0; i < n; i++) full[i] = PolyEval(coef, i);
        var regular = (double[])full.Clone();
        for (int i = 0; i < len; i++) regular[start + i] = spectrum[i];

        var step = new double[n];
        double firstFit = PolyEval(coef, xr[0]), lastFit = PolyEval(coef, xr[^1]);
        for (int i = 0; i < n; i++)
            step[i] = i < fitStart ? firstFit : i >= fitEnd ? lastFit : PolyEval(coef, i);

        var result = new SpectrumResult
        {
            RawSize = n, Alines = alines, StartIndex = start, EndIndex = end, FitStart = fitStart, FitEnd = fitEnd, RegularFull = regular,
            AveragedRaw = avgRaw, AveragedAnalytic = sum, UnwrappedPhase = measured, Spectrum = spectrum,
            ModelCoefficients = modelCoefficients, ModelCoefficientSpread = modelSpread, FullFitted = full, StepWise = step, PolynomialCoefficients = coef, PhaseSd = sd, Phases1 = ph1, Phases2 = ph2,
        };
        PeakSelection(result, s);
        return result;
    }

    /// <summary>Wavelength at u in [0,1] across the range: straight line plus a correction that vanishes at both ends.</summary>
    public static double ModelWavelength(double u, double l0, double l1, double[] c)
    {
        double corr = 0, up = 1;
        for (int m = 0; m < c.Length; m++) { corr += c[m] * up; up *= u; }
        return l0 + (l1 - l0) * u + u * (1 - u) * corr;
    }

    /// <summary>
    /// Fits the correction coefficients so that the measured fringe phase becomes an affine function of wavenumber
    /// (variable projection on the affine part, Levenberg-Marquardt on the coefficients). NaN / zero-weight pixels are ignored.
    /// </summary>
    public static double[] FitPinnedModel(double[] phase, double[] weight, double l0, double l1, int nCoef)
    {
        int len = phase.Length;
        var c = new double[nCoef];
        if (nCoef == 0) return c;
        var idx = Enumerable.Range(0, len).Where(i => double.IsFinite(phase[i]) && weight[i] > 0).ToArray();
        if (idx.Length < 8) return c;
        double wmax = idx.Max(i => weight[i]);
        double Cost(double[] cc, out double[] resid)
        {
            resid = new double[idx.Length];
            var k = new double[idx.Length];
            for (int q = 0; q < idx.Length; q++)
            {
                double u = idx[q] / (double)(len - 1);
                double lam = ModelWavelength(u, l0, l1, cc);
                // monotonic wavelength required
                double lam2 = ModelWavelength(Math.Min(u + 1e-3, 1), l0, l1, cc), lam1 = ModelWavelength(Math.Max(u - 1e-3, 0), l0, l1, cc);
                if (lam2 <= lam1 || lam <= 0) { for (int z = 0; z < resid.Length; z++) resid[z] = 1e3; return 1e12; }
                k[q] = 1000.0 / lam;
            }
            double sw = 0, swk = 0, swp = 0, swkk = 0, swkp = 0;
            for (int q = 0; q < idx.Length; q++)
            {
                double wq = weight[idx[q]] / wmax, y = phase[idx[q]];
                sw += wq; swk += wq * k[q]; swp += wq * y; swkk += wq * k[q] * k[q]; swkp += wq * k[q] * y;
            }
            double den = sw * swkk - swk * swk;
            double alpha = Math.Abs(den) < 1e-300 ? 0 : (sw * swkp - swk * swp) / den;
            double beta = (swp - alpha * swk) / sw;
            double cost = 0;
            for (int q = 0; q < idx.Length; q++)
            {
                double wq = Math.Sqrt(weight[idx[q]] / wmax);
                resid[q] = wq * (phase[idx[q]] - alpha * k[q] - beta);
                cost += resid[q] * resid[q];
            }
            return cost;
        }
        double lambda = 1e-2;
        double cur = Cost(c, out var r);
        for (int iter = 0; iter < 80; iter++)
        {
            var J = new double[idx.Length, nCoef];
            for (int m = 0; m < nCoef; m++)
            {
                var cp = (double[])c.Clone();
                double h = Math.Max(1e-3, Math.Abs(c[m]) * 1e-3) * (l1 - l0 > 0 ? 1 : -1);
                cp[m] += h;
                Cost(cp, out var r2);
                for (int q = 0; q < idx.Length; q++) J[q, m] = (r2[q] - r[q]) / h;
            }
            var A = new double[nCoef, nCoef + 1];
            for (int a = 0; a < nCoef; a++)
            {
                for (int b = 0; b < nCoef; b++) { double acc = 0; for (int q = 0; q < idx.Length; q++) acc += J[q, a] * J[q, b]; A[a, b] = acc + (a == b ? lambda * (acc + 1e-12) : 0); }
                double g = 0; for (int q = 0; q < idx.Length; q++) g += J[q, a] * r[q];
                A[a, nCoef] = -g;
            }
            var dx = SolveSmall(A, nCoef);
            var cn = new double[nCoef]; for (int m = 0; m < nCoef; m++) cn[m] = c[m] + dx[m];
            double nc = Cost(cn, out var rn);
            if (nc < cur) { c = cn; cur = nc; r = rn; lambda = Math.Max(lambda / 3, 1e-9); if (dx.All(v => Math.Abs(v) < 1e-7)) break; }
            else lambda = Math.Min(lambda * 4, 1e6);
        }
        return c;
    }

    static double[] SolveSmall(double[,] A, int m)
    {
        for (int col = 0; col < m; col++)
        {
            int piv = col;
            for (int r = col + 1; r < m; r++) if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
            if (piv != col) for (int q = 0; q <= m; q++) (A[col, q], A[piv, q]) = (A[piv, q], A[col, q]);
            double d = A[col, col];
            if (Math.Abs(d) < 1e-300) continue;
            for (int r = 0; r < m; r++)
            {
                if (r == col) continue;
                double f = A[r, col] / d;
                for (int q = col; q <= m; q++) A[r, q] -= f * A[col, q];
            }
        }
        var x = new double[m];
        for (int i = 0; i < m; i++) x[i] = Math.Abs(A[i, i]) < 1e-300 ? 0 : A[i, m] / A[i, i];
        return x;
    }

    /// <summary>Unwrap one sample relative to its already unwrapped neighbour.</summary>
    static double Unwrap1(double prevUnwrapped, double wrapped)
    {
        double d = wrapped - prevUnwrapped;
        return wrapped - 2 * Math.PI * Math.Round(d / (2 * Math.PI));
    }

    /// <summary>"Hilbert Phases (with peak selection)": phases at the fringe extrema, minus their best line.</summary>
    static void PeakSelection(SpectrumResult r, SpectrumSettings s)
    {
        int lo = r.FitStart, hi = r.FitEnd;
        var real = new double[r.RawSize];
        for (int i = 0; i < real.Length; i++) real[i] = r.AveragedAnalytic[i].Real;
        var peaks = FindPeaks(real, lo, hi, s.PeakThreshold)
            .Where(pk => { int ix = pk - r.StartIndex; return ix >= 0 && ix < r.UnwrappedPhase.Length && double.IsFinite(r.UnwrappedPhase[ix]); }).ToList();
        r.PeakCount = peaks.Count;
        if (peaks.Count < 2) return;
        var y = new double[peaks.Count]; var x = new double[peaks.Count];
        for (int i = 0; i < peaks.Count; i++)
        {
            int idx = Math.Clamp(peaks[i] - r.StartIndex, 0, r.UnwrappedPhase.Length - 1);
            y[i] = r.UnwrappedPhase[idx];
            x[i] = peaks[i] - peaks[0];
        }
        var coef = PolynomialFit(x, y, 1);
        var fit = new double[y.Length];
        var res = new double[y.Length];
        for (int i = 0; i < y.Length; i++) { fit[i] = PolyEval(coef, x[i]); res[i] = y[i] - fit[i]; }
        r.PeakPhases = y; r.PeakPhaseFit = fit; r.PeakPhaseStdDev = PhaseTools.StdDev(res);
    }

    /// <summary>Local extrema of <paramref name="v"/> between lo and hi whose step exceeds <paramref name="threshold"/> ("Our Peaks DBL").</summary>
    public static List<int> FindPeaks(double[] v, int lo, int hi, double threshold)
    {
        var list = new List<int>();
        hi = Math.Min(hi, v.Length);
        for (int i = lo + 1; i < hi - 1; i++)
        {
            bool up = v[i] > v[i - 1], down = v[i + 1] < v[i];
            bool dn = v[i] < v[i - 1], upn = v[i + 1] > v[i];
            if (((up && down) || (dn && upn)) && Math.Abs(v[i] - v[i - 1]) > threshold) list.Add(i);
        }
        return list;
    }

    // ------------------------------------------------------------------------------------------ polynomial helpers

    /// <summary>Least-squares polynomial (coefficients in increasing power, in x normalised internally for stability).</summary>
    public static double[] PolynomialFit(double[] x, double[] y, int order)
    {
        // normalise x to [-1,1], solve normal equations, then convert back to powers of the raw x
        double x0 = x.Min(), x1 = x.Max();
        double c = (x0 + x1) / 2, h = Math.Max((x1 - x0) / 2, 1e-12);
        int m = order + 1;
        var A = new double[m, m + 1];
        for (int i = 0; i < x.Length; i++)
        {
            double t = (x[i] - c) / h;
            var pw = new double[2 * m];
            pw[0] = 1; for (int k = 1; k < pw.Length; k++) pw[k] = pw[k - 1] * t;
            for (int r = 0; r < m; r++)
            {
                for (int q = 0; q < m; q++) A[r, q] += pw[r + q];
                A[r, m] += pw[r] * y[i];
            }
        }
        for (int col = 0; col < m; col++)
        {
            int piv = col;
            for (int r = col + 1; r < m; r++) if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
            if (piv != col) for (int q = 0; q <= m; q++) (A[col, q], A[piv, q]) = (A[piv, q], A[col, q]);
            double d = A[col, col];
            if (Math.Abs(d) < 1e-300) continue;
            for (int r = 0; r < m; r++)
            {
                if (r == col) continue;
                double f = A[r, col] / d;
                for (int q = col; q <= m; q++) A[r, q] -= f * A[col, q];
            }
        }
        var ct = new double[m];            // coefficients in t
        for (int i = 0; i < m; i++) ct[i] = Math.Abs(A[i, i]) < 1e-300 ? 0 : A[i, m] / A[i, i];
        // expand sum ct[i] * ((x-c)/h)^i into powers of x
        var res = new double[m];
        var binom = new double[m, m];
        for (int i = 0; i < m; i++) { binom[i, 0] = 1; for (int k = 1; k <= i; k++) binom[i, k] = binom[i - 1, k - 1] + (k <= i - 1 ? binom[i - 1, k] : 0); }
        for (int i = 0; i < m; i++)
            for (int k = 0; k <= i; k++)
                res[k] += ct[i] / Math.Pow(h, i) * binom[i, k] * Math.Pow(-c, i - k);
        return res;
    }

    public static double PolyEval(double[] coef, double x)
    {
        double r = 0;
        for (int i = coef.Length - 1; i >= 0; i--) r = r * x + coef[i];
        return r;
    }

    // ------------------------------------------------------------------------------------------ display helpers

    /// <summary>FFT of the raw row without any interpolation ("FFT w/o any interpolation"): LV_FFT, size n/2, dB.</summary>
    public static double[] PlainFft(byte[] frame, int row, int rawSize)
    {
        var x = new double[rawSize];
        for (int i = 0; i < rawSize; i++) x[i] = frame[row * rawSize + i];
        return PhaseTools.RealFftMagnitude(x, rawSize / 2, true);
    }
}
