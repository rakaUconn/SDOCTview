using System.Numerics;

namespace SdOct.Core.Spectrum;

/// <summary>Complex FFT of any length (radix-2, Bluestein otherwise). Forward is unscaled; inverse divides by N (NI convention).</summary>
public static class ComplexFft
{
    public static Complex[] Forward(ReadOnlySpan<Complex> x) => Transform(x, false);
    public static Complex[] Inverse(ReadOnlySpan<Complex> x) => Transform(x, true);

    static Complex[] Transform(ReadOnlySpan<Complex> x, bool inverse)
    {
        int n = x.Length;
        Complex[] r;
        if (n == 0) return Array.Empty<Complex>();
        if ((n & (n - 1)) == 0) { r = x.ToArray(); Radix2(r, inverse); }
        else r = Bluestein(x, inverse);
        if (inverse) for (int i = 0; i < n; i++) r[i] /= n;
        return r;
    }

    static void Radix2(Complex[] a, bool inverse)
    {
        int n = a.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (a[i], a[j]) = (a[j], a[i]);
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2 * Math.PI / len * (inverse ? 1 : -1);
            var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                for (int k = 0; k < len / 2; k++)
                {
                    var u = a[i + k];
                    var v = a[i + k + len / 2] * w;
                    a[i + k] = u + v;
                    a[i + k + len / 2] = u - v;
                    w *= wl;
                }
            }
        }
    }

    static Complex[] Bluestein(ReadOnlySpan<Complex> x, bool inverse)
    {
        int n = x.Length;
        int m = 1; while (m < 2 * n - 1) m <<= 1;
        double sign = inverse ? 1 : -1;
        var w = new Complex[n];
        for (int k = 0; k < n; k++)
        {
            double ang = sign * Math.PI * ((long)k * k % (2L * n)) / n;
            w[k] = new Complex(Math.Cos(ang), Math.Sin(ang));
        }
        var a = new Complex[m]; var b = new Complex[m];
        for (int k = 0; k < n; k++) a[k] = x[k] * w[k];
        b[0] = Complex.Conjugate(w[0]);
        for (int k = 1; k < n; k++) b[k] = b[m - k] = Complex.Conjugate(w[k]);
        Radix2(a, false); Radix2(b, false);
        for (int i = 0; i < m; i++) a[i] *= b[i];
        Radix2(a, true);
        var r = new Complex[n];
        for (int k = 0; k < n; k++) r[k] = a[k] / m * w[k];
        return r;
    }
}
