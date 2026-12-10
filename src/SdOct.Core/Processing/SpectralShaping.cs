namespace SdOct.Core.Processing;

/// <summary>Apodisation window over the k-linear samples (GPU path; the OCTLib CPU path only knows Hann).</summary>
public enum WindowType { None = 0, Hann = 1, Hamming = 2 }

/// <summary>
/// Spectral shaping: the fringe amplitude follows the source spectrum, which for a Gaussian-like source limits the effective bandwidth and
/// broadens the axial point spread function. Weighting every camera pixel with a power of 1 / spectrum flattens the fringe envelope and
/// widens the usable bandwidth (at the price of amplifying noise at the spectrum edges, which is limited by a cap and a cut-off).
/// </summary>
public static class SpectralShaping
{
    /// <summary>
    /// Source spectrum per pixel: the stored background (reference arm) if given, otherwise the mean over the A-lines of the frame,
    /// smoothed with a Gaussian that removes the fringes (sigma in pixels; fringes with periods well below 2.5 sigma vanish).
    /// </summary>
    public static double[] Envelope(byte[] frame, int alines, int n, byte[]? background, double sigma = 20)
    {
        var raw = new double[n];
        if (background is { } bg && bg.Length == n) for (int i = 0; i < n; i++) raw[i] = bg[i];
        else
        {
            for (int j = 0; j < alines; j++) for (int i = 0; i < n; i++) raw[i] += frame[j * n + i];
            for (int i = 0; i < n; i++) raw[i] /= alines;
        }
        int rad = (int)Math.Ceiling(3 * sigma);
        var ker = new double[2 * rad + 1]; double ks = 0;
        for (int k = -rad; k <= rad; k++) { ker[k + rad] = Math.Exp(-0.5 * k * k / (sigma * sigma)); ks += ker[k + rad]; }
        var env = new double[n];
        for (int i = 0; i < n; i++)
        {
            double acc = 0, w = 0;
            for (int k = -rad; k <= rad; k++)
            {
                int q = i + k; if (q < 0 || q >= n) continue;
                acc += ker[k + rad] * raw[q]; w += ker[k + rad];
            }
            env[i] = acc / w;
        }
        return env;
    }

    /// <summary>
    /// Weights (Emax / E)^strength, limited to <paramref name="cap"/>; pixels below <paramref name="cutoff"/> * Emax get weight 0 (they carry only noise).
    /// The weights are normalised to a mean of 1 over the pixels that are kept so that the dB scale stays comparable.
    /// </summary>
    public static float[] Weights(double[] envelope, double strength, double cutoff = 0.05, double cap = 8)
    {
        int n = envelope.Length;
        double emax = envelope.Max();
        var w = new double[n];
        if (emax <= 0) return Enumerable.Repeat(1f, n).ToArray();
        double sum = 0; int kept = 0;
        for (int i = 0; i < n; i++)
        {
            if (envelope[i] < cutoff * emax) continue;
            w[i] = Math.Min(cap, Math.Pow(emax / envelope[i], strength));
            sum += w[i]; kept++;
        }
        double norm = kept > 0 ? sum / kept : 1;
        return w.Select(v => (float)(v / norm)).ToArray();
    }
}
