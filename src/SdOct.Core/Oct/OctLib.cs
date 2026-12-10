using System.Runtime.InteropServices;

namespace SdOct.Core.Oct;

/// <summary>
/// P/Invoke declarations for OCTLib_64.dll (OCTLab, S. Baranov; FFTW based).
/// Prototypes are taken from OCTLib's own sources (user.lib\code\*.cpp). Argument order matches the
/// Call Library Function nodes used by the original LabVIEW wrapper VIs.
/// All buffers are row-major: row = A-line (length X), Y rows.
/// </summary>
internal static unsafe class OctLib
{
    const string Dll = "OCTLib_64.dll";

    // linear-in-wavelength fringe -> k-linear interpolation + FFT (intensity, phase, Re, Im)
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_lin_int_fft_i16(uint X, uint Y, uint start, uint end, sbyte hann, sbyte dB,
        double* spectrum, short* input, double* intensity, double* phase, double* re, double* im);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_lin_int_fft_u8(uint X, uint Y, uint start, uint end, sbyte hann, sbyte dB,
        double* spectrum, byte* input, double* intensity, double* phase, double* re, double* im);

    // simple FFT (fringe already linear in k)
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_simple_fft_i16(uint X, uint Y, sbyte hann, sbyte dB,
        short* input, double* intensity, double* phase);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_smpl_lin_fft_u8(uint X, uint Y, uint start, uint end, sbyte hann, sbyte dB,
        double* spectrum, byte* input, double* intensity, double* phase);

    // resample fringes from wavelength space to linear k (same routine as LinInterp.dll of the LabVIEW project)
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_linear_interpl(uint X, uint Y, double* spectrum, double* input, double* output);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_phase_calibration(uint X, uint Y, uint level, double* reference, double* data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_simple_threshold2(uint size, double min, double max, double newMin, double newMax,
        double* reference, double* data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_simple_doppl_fl(uint X, uint Y, double min, double max, double* reference, double* data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_doppler_fltr(uint X, uint Y, uint xd, uint yd, double min, double max,
        double* intensity, double* re, double* im, double* output);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_variance_map_fl(uint X, uint Y, uint xd, uint yd, double min, double max,
        double* input, double* output);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte OL_contrast_map_fl(uint X, uint Y, uint xd, uint yd, double min, double max,
        double* input, double* output);
}
