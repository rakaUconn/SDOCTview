namespace SdOct.Core.Oct;

/// <summary>"image processing" selector of OL_Engine_Austin.</summary>
public enum ImageProcessing : ushort { None = 0, SimpleDoppler = 1, Doppler = 2, Variance = 3, Contrast = 4 }

/// <summary>"OCT System Type" selector of the main VI.</summary>
public enum OctSystemType : ushort { Normal = 0, LinearK = 1 }

public sealed class EngineSettings
{
    /// <summary># of A-lines per B-scan (rows).</summary>
    public int AlineCount { get; set; } = 1000;
    /// <summary>RAW A-line size in pixels (camera line length).</summary>
    public int RawAlineSize { get; set; } = 2048;
    public bool Hanning { get; set; } = true;
    /// <summary>true = 20*log10 (DB FFT), false = LINEAR FFT.</summary>
    public bool Decibel { get; set; } = true;
    public bool PhaseCorrection { get; set; }
    public int CalibrationDepthLevel { get; set; }
    public ImageProcessing ImageProcessing { get; set; } = ImageProcessing.None;
    public int CellHeight { get; set; } = 2;
    public int CellWidth { get; set; } = 2;
    public double IntensityMax { get; set; } = 80;
    public double IntensityMin { get; set; } = 20;
    /// <summary>Wavelength (nm) of each camera pixel; only used for <see cref="OctSystemType.Normal"/>.</summary>
    public double[] Spectrum { get; set; } = Array.Empty<double>();
    /// <summary>
    /// Vendor k-linearisation table (fractional pixel position of every k-linear sample). When set, <see cref="OctSystemType.Normal"/>
    /// data are resampled with it (instead of <see cref="Spectrum"/>) before the FFT.
    /// </summary>
    public double[]? PixelMap { get; set; }
}

/// <summary>
/// Result buffers of one B-scan. Arrays are row-major [A-line][depth] and are reused between calls.
/// </summary>
public sealed class BScanResult
{
    public int Alines, Depth;
    public double[] Intensity = Array.Empty<double>();
    public double[] Phase = Array.Empty<double>();
    public double[] Re = Array.Empty<double>();
    public double[] Im = Array.Empty<double>();
    /// <summary>Doppler / variance / contrast image, packed [Alines-cellWidth][Depth-cellHeight] (empty if none).</summary>
    public double[] Image = Array.Empty<double>();
    public int ImageRows, ImageCols;
    public bool NewBuffersCreated;
    public bool Status;
}

/// <summary>
/// C# port of OL_Engine_Austin_I16.vi (Normal) and OL_Engine_simple_linear_k_I16.vi (Linear K).
/// The numerics are performed by OCTLib_64.dll exactly as in LabVIEW.
/// </summary>
public sealed unsafe class OctEngine
{
    readonly BScanResult _r = new();

    public BScanResult Process(OctSystemType type, EngineSettings s, short[] frame)
        => type == OctSystemType.Normal
            ? (s.PixelMap is { Length: > 0 } ? ProcessMapped(s, frame) : ProcessNormal(s, frame))
            : ProcessLinearK(s, frame);

    /// <summary>Allocate (or reuse) buffers; returns true when anything had to be re-created.</summary>
    static bool Ensure(ref double[] a, int n)
    {
        if (a.Length == n) return false;
        a = new double[n];
        return true;
    }

    BScanResult ProcessNormal(EngineSettings s, short[] frame)
    {
        int X = s.RawAlineSize, Y = s.AlineCount;
        uint start = 0, end = (uint)X;
        int size = (int)(end - start);
        int W = size / 2;
        var r = _r;
        r.Status = false;
        if (frame.Length != X * Y || s.Spectrum.Length < size || W < 1) return r;

        bool created = false;
        created |= Ensure(ref r.Intensity, Y * W);
        created |= Ensure(ref r.Phase, Y * W);
        created |= Ensure(ref r.Re, Y * W);
        created |= Ensure(ref r.Im, Y * W);
        r.Alines = Y; r.Depth = W;

        int cw = s.CellWidth, ch = s.CellHeight;
        int imgRows = Math.Max(Y - cw, 0), imgCols = Math.Max(W - ch, 0);
        created |= Ensure(ref r.Image, imgRows * imgCols);
        r.ImageRows = imgRows; r.ImageCols = imgCols;
        r.NewBuffersCreated = created;

        fixed (double* spec = s.Spectrum)
        fixed (short* inp = frame)
        fixed (double* inten = r.Intensity)
        fixed (double* ph = r.Phase)
        fixed (double* re = r.Re)
        fixed (double* im = r.Im)
        {
            if (OctLib.OL_lin_int_fft_i16((uint)X, (uint)Y, start, end, (sbyte)(s.Hanning ? 1 : 0),
                    (sbyte)(s.Decibel ? 1 : 0), spec, inp, inten, ph, re, im) != 0) return r;

            PostProcess(s, r, W, Y);
        }
        r.Status = true;
        return r;
    }


    /// <summary>Phase calibration and the selected image processing (Doppler, variance, contrast, threshold) on r.Intensity/Phase/Re/Im.</summary>
    static void PostProcess(EngineSettings s, BScanResult r, int W, int Y)
    {
        int cw = s.CellWidth, ch = s.CellHeight;
        fixed (double* inten = r.Intensity)
        fixed (double* ph = r.Phase)
        fixed (double* re = r.Re)
        fixed (double* im = r.Im)
        {
            if (s.PhaseCorrection)
            {
                int level = s.CalibrationDepthLevel == 0 ? 1 : s.CalibrationDepthLevel;
                var refCol = new double[Y];
                for (int j = 0; j < Y; j++) refCol[j] = r.Phase[j * W + Math.Min(s.CalibrationDepthLevel, W - 1)];
                fixed (double* rc = refCol)
                    OctLib.OL_phase_calibration((uint)W, (uint)Y, (uint)level, rc, ph);
            }

            fixed (double* img = r.Image)
            {
                switch (s.ImageProcessing)
                {
                    case ImageProcessing.None:
                        OctLib.OL_simple_threshold2((uint)(W * Y), s.IntensityMin, s.IntensityMax, 0, 0, inten, ph);
                        break;
                    case ImageProcessing.SimpleDoppler:
                        OctLib.OL_simple_doppl_fl((uint)W, (uint)Y, s.IntensityMin, s.IntensityMax, inten, ph);
                        break;
                    case ImageProcessing.Doppler:
                        OctLib.OL_doppler_fltr((uint)W, (uint)Y, (uint)ch, (uint)cw, s.IntensityMin, s.IntensityMax, inten, re, im, img);
                        break;
                    case ImageProcessing.Variance:
                        OctLib.OL_variance_map_fl((uint)W, (uint)Y, (uint)ch, (uint)cw, s.IntensityMin, s.IntensityMax, inten, img);
                        break;
                    case ImageProcessing.Contrast:
                        OctLib.OL_contrast_map_fl((uint)W, (uint)Y, (uint)ch, (uint)cw, s.IntensityMin, s.IntensityMax, inten, img);
                        break;
                }
            }
        }
    }

    /// <summary>
    /// Normal system with a vendor pixel map: resample every A-line at the tabulated fractional pixel positions (linear
    /// interpolation, so the samples are equally spaced in k), Hann window, FFT, dB, phase - the processing of the vendor's own software.
    /// </summary>
    BScanResult ProcessMapped(EngineSettings s, short[] frame)
    {
        int X = s.RawAlineSize, Y = s.AlineCount, W = X / 2;
        var r = _r;
        r.Status = false;
        var map = s.PixelMap!;
        if (frame.Length != X * Y || map.Length < X || W < 1) return r;
        bool created = Ensure(ref r.Intensity, Y * W) | Ensure(ref r.Phase, Y * W) | Ensure(ref r.Re, Y * W) | Ensure(ref r.Im, Y * W);
        r.Alines = Y; r.Depth = W;
        int cw = s.CellWidth, ch = s.CellHeight;
        int imgRows = Math.Max(Y - cw, 0), imgCols = Math.Max(W - ch, 0);
        created |= Ensure(ref r.Image, imgRows * imgCols);
        r.ImageRows = imgRows; r.ImageCols = imgCols;
        r.NewBuffersCreated = created;

        var li = new int[X]; var wt = new double[X]; var hann = new double[X];
        for (int j = 0; j < X; j++)
        {
            double pos = Math.Clamp(map[j], 0, X - 1);
            int a = Math.Min((int)Math.Floor(pos), X - 2);
            li[j] = a; wt[j] = pos - a;
            hann[j] = s.Hanning ? 0.5 * (1 - Math.Cos(2 * Math.PI * j / X)) : 1.0;
        }
        bool db = s.Decibel;
        System.Threading.Tasks.Parallel.For(0, Y, () => new System.Numerics.Complex[X], (line, _, buf) =>
        {
            int o = line * X;
            for (int j = 0; j < X; j++)
                buf[j] = hann[j] * ((1 - wt[j]) * frame[o + li[j]] + wt[j] * frame[o + li[j] + 1]);
            var f = Spectrum.ComplexFft.Forward(buf);
            int od = line * W;
            for (int k = 0; k < W; k++)
            {
                double fr = f[k].Real, fi = k == 0 ? 0 : f[k].Imaginary;
                double mag = k == 0 ? Math.Abs(fr) : Math.Sqrt(fr * fr + fi * fi);
                r.Intensity[od + k] = db ? 20 * Math.Log10(Math.Max(mag, 1e-6)) : mag;
                r.Phase[od + k] = k == 0 ? 0 : Math.Atan2(fi, fr);
                r.Re[od + k] = fr; r.Im[od + k] = fi;
            }
            return buf;
        }, _ => { });
        PostProcess(s, r, W, Y);
        r.Status = true;
        return r;
    }

    BScanResult ProcessLinearK(EngineSettings s, short[] frame)
    {
        int X = s.RawAlineSize, Y = s.AlineCount;
        int W = X / 2;
        var r = _r;
        r.Status = false;
        if (frame.Length != X * Y || W < 1) return r;
        bool created = Ensure(ref r.Intensity, Y * W) | Ensure(ref r.Phase, Y * W);
        r.Alines = Y; r.Depth = W;
        r.NewBuffersCreated = created;
        r.Image = Array.Empty<double>(); r.ImageRows = r.ImageCols = 0;
        fixed (short* inp = frame)
        fixed (double* inten = r.Intensity)
        fixed (double* ph = r.Phase)
        {
            r.Status = OctLib.OL_simple_fft_i16((uint)X, (uint)Y, (sbyte)(s.Hanning ? 1 : 0),
                (sbyte)(s.Decibel ? 1 : 0), inp, inten, ph) == 0;
        }
        return r;
    }
}
