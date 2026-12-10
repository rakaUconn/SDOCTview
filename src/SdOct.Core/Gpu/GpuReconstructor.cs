using System.Runtime.InteropServices;
using System.Text;

namespace SdOct.Core.Gpu;

public enum EnFaceProjection { None = 0, Mean = 1, Max = 2, DepthSlice = 3 }

/// <summary>
/// CUDA reconstruction of a whole B-scan (sdoctgpu.dll, source in native\SdOctGpu): background subtraction, linear-k interpolation,
/// Hann window, cuFFT, dB magnitude, phase and an optional depth projection (mean / max / slice) for the live en-face view.
/// The same maths as OCTLib, in single precision.
/// </summary>
public sealed unsafe class GpuReconstructor : IDisposable
{
    const string Dll = "sdoctgpu";

    [DllImport(Dll)] static extern int sdgpu_device_info(StringBuilder name, int len, out ulong totalMem, out int major, out int minor);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sdgpu_last_error();
    [DllImport(Dll)] static extern IntPtr sdgpu_create(int rawSize, int alines);
    [DllImport(Dll)] static extern void sdgpu_destroy(IntPtr h);
    [DllImport(Dll)] static extern int sdgpu_set_calibration(IntPtr h, double* spectrum, int hann, int db);
    [DllImport(Dll)] static extern int sdgpu_set_background(IntPtr h, byte* bg);
    [DllImport(Dll)] static extern int sdgpu_set_window(IntPtr h, int type, int bandOnly, float center, float halfWidth);
    [DllImport(Dll)] static extern int sdgpu_set_shaping(IntPtr h, float* weights);
    [DllImport(Dll)] static extern int sdgpu_set_dispersion(IntPtr h, int enabled, float a2, float a3, float center, float halfWidth);
    [DllImport(Dll)] static extern int sdgpu_set_pixel_map(IntPtr h, double* pos, int hann, int db);
    [DllImport(Dll)] static extern int sdgpu_process(IntPtr h, byte* frame, float* inten, float* phase, float* re, float* im,
        int mode, int d0, int d1, float* enface, float thrMin, float thrMax, int thrPhase);

    static readonly Lazy<bool> _loaded = new(Preload);
    IntPtr _h;
    readonly int _n, _alines;

    public int Depth => _n / 2;
    public int Alines => _alines;

    /// <summary>Makes sure cufft64_11.dll (CUDA toolkit) and sdoctgpu.dll can be found; true when a CUDA device answers.</summary>
    static bool Preload()
    {
        try
        {
            string? cufft = FindCuda("cufft64_11.dll");
            if (cufft is not null) NativeLibrary.Load(cufft);
            return sdgpu_device_info(new StringBuilder(256), 256, out _, out _, out _) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    static string? FindCuda(string file)
    {
        var local = Path.Combine(AppContext.BaseDirectory, file);
        if (File.Exists(local)) return local;
        var dirs = new List<string>();
        var cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrEmpty(cudaPath)) dirs.Add(Path.Combine(cudaPath, "bin"));
        const string root = @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA";
        if (Directory.Exists(root))
            dirs.AddRange(Directory.GetDirectories(root).OrderByDescending(d => d).Select(d => Path.Combine(d, "bin")));
        foreach (var d in dirs) { var p = Path.Combine(d, file); if (File.Exists(p)) return p; }
        return null;
    }

    public static bool IsAvailable => _loaded.Value;

    public static string? DeviceDescription()
    {
        if (!IsAvailable) return null;
        var sb = new StringBuilder(256);
        if (sdgpu_device_info(sb, 256, out var mem, out var maj, out var min) != 0) return null;
        return $"{sb} (sm_{maj}{min}, {mem / (1024 * 1024)} MB)";
    }

    static string LastError() => Marshal.PtrToStringAnsi(sdgpu_last_error()) ?? "unknown CUDA error";

    public GpuReconstructor(int rawSize, int alines)
    {
        if (!IsAvailable) throw new InvalidOperationException("No usable CUDA GPU / cuFFT found.");
        _n = rawSize; _alines = alines;
        _h = sdgpu_create(rawSize, alines);
        if (_h == IntPtr.Zero) throw new InvalidOperationException("GPU init failed: " + LastError());
    }

    /// <summary>spectrum = wavelengths (nm) for "Normal" systems, null when the camera is already linear in k.</summary>
    public void SetCalibration(double[]? spectrum, bool hanning, bool decibel) =>
        SetCalibration(spectrum, hanning ? Processing.WindowType.Hann : Processing.WindowType.None, decibel);

    /// <summary>spectrum = wavelengths (nm) for "Normal" systems, null when the camera is already linear in k. The window is over the whole line; see <see cref="SetWindow"/>.</summary>
    public void SetCalibration(double[]? spectrum, Processing.WindowType window, bool decibel)
    {
        int hanning = (int)window;
        double[]? s = null;
        if (spectrum is not null) s = Oct.OctOps.Sanitize(spectrum, _n);
        int rc;
        if (s is null) rc = sdgpu_set_calibration(_h, null, hanning, decibel ? 1 : 0);
        else fixed (double* p = s) rc = sdgpu_set_calibration(_h, p, hanning, decibel ? 1 : 0);
        if (rc != 0) throw new InvalidOperationException(LastError());
    }

    /// <summary>Vendor k-linearisation table: sample j of the k-linear spectrum is taken at fractional pixel position pixelPositions[j].</summary>
    public void SetPixelMap(double[] pixelPositions, bool hanning, bool decibel) =>
        SetPixelMap(pixelPositions, hanning ? Processing.WindowType.Hann : Processing.WindowType.None, decibel);

    public void SetPixelMap(double[] pixelPositions, Processing.WindowType window, bool decibel)
    {
        int hanning = (int)window;
        if (pixelPositions.Length < _n) throw new ArgumentException("pixel map shorter than the line");
        int rc;
        fixed (double* p = pixelPositions) rc = sdgpu_set_pixel_map(_h, p, hanning, decibel ? 1 : 0);
        if (rc != 0) throw new InvalidOperationException(LastError());
    }

    /// <summary>
    /// Numerical dispersion compensation: the analytic k-domain signal is multiplied by exp(-i (a2 x^2 + a3 x^3)),
    /// x = (sample - center) / halfWidth (phases in radians at |x| = 1). Disabled = the plain reconstruction.
    /// </summary>
    public void SetDispersion(bool enabled, float a2, float a3, float center, float halfWidth)
    {
        if (sdgpu_set_dispersion(_h, enabled ? 1 : 0, a2, a3, center, halfWidth) != 0) throw new InvalidOperationException(LastError());
    }

    /// <summary>
    /// Window over the k-linear samples (call after the calibration). bandOnly: apply it inside the lit band (centre, half width in samples)
    /// and zero everything outside; false: over the whole line.
    /// </summary>
    public void SetWindow(Processing.WindowType type, bool bandOnly, double center, double halfWidth)
    {
        if (sdgpu_set_window(_h, (int)type, bandOnly ? 1 : 0, (float)center, (float)halfWidth) != 0) throw new InvalidOperationException(LastError());
    }

    /// <summary>Per-pixel weights applied to the fringe before the k-linearisation (spectral shaping); null = off.</summary>
    public void SetShaping(float[]? weights)
    {
        int rc;
        if (weights is null || weights.Length != _n) rc = sdgpu_set_shaping(_h, null);
        else fixed (float* p = weights) rc = sdgpu_set_shaping(_h, p);
        if (rc != 0) throw new InvalidOperationException(LastError());
    }

    public void SetBackground(byte[]? bg)
    {
        int rc;
        if (bg is null || bg.Length != _n) rc = sdgpu_set_background(_h, null);
        else fixed (byte* p = bg) rc = sdgpu_set_background(_h, p);
        if (rc != 0) throw new InvalidOperationException(LastError());
    }

    /// <summary>Reconstruct one frame (U8, alines x rawSize). Output arrays (row-major [A-line][depth]) may be null.</summary>
    public void Process(byte[] frame, float[]? intensity, float[]? phase = null, float[]? re = null, float[]? im = null,
        EnFaceProjection projection = EnFaceProjection.None, int depthStart = 0, int depthEnd = 0, float[]? enface = null,
        float phaseThresholdMin = 0, float phaseThresholdMax = 0, bool thresholdPhase = false)
    {
        if (frame.Length != _n * _alines) throw new ArgumentException("frame size");
        fixed (byte* f = frame)
        fixed (float* pi = intensity) fixed (float* pp = phase) fixed (float* pr = re) fixed (float* pm = im) fixed (float* pe = enface)
        {
            int rc = sdgpu_process(_h, f, intensity is null ? null : pi, phase is null ? null : pp, re is null ? null : pr,
                im is null ? null : pm, (int)projection, depthStart, depthEnd, enface is null ? null : pe,
                phaseThresholdMin, phaseThresholdMax, thresholdPhase ? 1 : 0);
            if (rc != 0) throw new InvalidOperationException("GPU process failed: " + LastError());
        }
    }

    public void Dispose()
    {
        if (_h != IntPtr.Zero) { sdgpu_destroy(_h); _h = IntPtr.Zero; }
    }
}
