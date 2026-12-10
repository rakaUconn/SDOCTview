namespace SdOct.Core.Oct;

/// <summary>Public entry points to the OCTLib routines used by the spectrum tools.</summary>
public static unsafe class OctOps
{
    /// <summary>
    /// OCTLib keys the spectrum in a std::map, so it must be strictly increasing. Noisy or stepwise (plateau) spectra
    /// are made strictly increasing with a negligible nanometre-scale epsilon; this also guards the native code against
    /// out-of-range interpolation indices.
    /// </summary>
    public static double[] Sanitize(double[] spectrum, int minLength)
    {
        var r = new double[Math.Max(minLength, spectrum.Length)];
        Array.Copy(spectrum, r, spectrum.Length);
        for (int i = spectrum.Length; i < r.Length; i++) r[i] = spectrum.Length > 0 ? spectrum[^1] : 0;
        for (int i = 0; i < r.Length; i++) if (!double.IsFinite(r[i])) r[i] = i > 0 ? r[i - 1] : 0;
        for (int i = 1; i < r.Length; i++) if (r[i] <= r[i - 1]) r[i] = r[i - 1] + 1e-7;
        return r;
    }

    /// <summary>
    /// "OL_simple_lin_FFT" for U8 data: linear interpolation to k-space with <paramref name="spectrum"/> (nm, ascending,
    /// length &gt;= end-start) followed by FFT. Returns intensity [alines][(end-start)/2].
    /// </summary>
    public static double[] SimpleLinFftU8(byte[] frame, int alines, int rawSize, double[] spectrum, bool hanning, bool decibel,
        int start = 0, int end = -1)
    {
        if (end < 0) end = rawSize;
        int w = (end - start) / 2;
        var inten = new double[alines * w];
        var phase = new double[alines * w];
        var spec = Sanitize(spectrum, end - start);
        fixed (double* sp = spec) fixed (byte* inp = frame) fixed (double* ip = inten) fixed (double* pp = phase)
            OctLib.OL_smpl_lin_fft_u8((uint)rawSize, (uint)alines, (uint)start, (uint)end, (sbyte)(hanning ? 1 : 0),
                (sbyte)(decibel ? 1 : 0), sp, inp, ip, pp);
        return inten;
    }

    /// <summary>"Linear_k_fringe_U8": resample every A-line of a U8 frame into linear wavenumber space.</summary>
    public static double[] LinearKFringeU8(byte[] frame, int alines, int rawSize, double[] spectrum)
    {
        var inp = new double[alines * rawSize];
        for (int i = 0; i < inp.Length; i++) inp[i] = frame[i];
        var outp = new double[inp.Length];
        var spec = Sanitize(spectrum, rawSize);
        fixed (double* sp = spec) fixed (double* ip = inp) fixed (double* op = outp)
            OctLib.OL_linear_interpl((uint)rawSize, (uint)alines, sp, ip, op);
        return outp;
    }
}
