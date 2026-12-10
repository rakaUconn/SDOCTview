namespace SdOct.Core.Scan;

/// <summary>Two analog-output channels (ao0, ao1) sharing one sample interval.</summary>
public sealed class GalvoWaveform
{
    public double Dt;                 // seconds per sample
    public float[] Ch0 = Array.Empty<float>();
    public float[] Ch1 = Array.Empty<float>();
    public int Length => Ch0.Length;
}

/// <summary>
/// Ports of the LabVIEW "Waveform Generation *.vi" sub-VIs. Intermediate values use the same precision as the VIs
/// (double math, single-precision arrays) so outputs match LabVIEW sample for sample.
/// </summary>
public static class GalvoWaveforms
{
    // LabVIEW rounds half to even when a float is wired to an integer input.
    static int RoundNearest(double v) => (int)Math.Round(v, MidpointRounding.ToEven);

    /// <summary>LabVIEW "Rotate 1D Array": positive n moves the last n elements to the front.</summary>
    static float[] Rotate(float[] a, int n)
    {
        int len = a.Length;
        if (len == 0) return a;
        int k = ((n % len) + len) % len;
        var r = new float[len];
        for (int i = 0; i < len; i++) r[(i + k) % len] = a[i];
        return r;
    }

    static float[] Repeat(float[] a, int times)
    {
        times = Math.Max(times, 1);
        var r = new float[a.Length * times];
        for (int t = 0; t < times; t++) Array.Copy(a, 0, r, t * a.Length, a.Length);
        return r;
    }

    /// <summary>
    /// Sawtooth of the 2D/3D OCT waveform VIs: linear ramp over round(N*0.95) samples (value i*span/(N-1) - span/2),
    /// then a linear return to the start value over the remaining samples.
    /// </summary>
    static float[] Sawtooth(double n, double span, double splitFactor = 0.95)
    {
        int nr = RoundNearest(n * splitFactor);
        double m = n - nr;
        int mi = (int)m;
        var r = new float[nr + Math.Max(mi, 0)];
        for (int i = 0; i < nr; i++) r[i] = (float)(i * (span / (n - 1)) - span / 2.0);
        float last = nr > 0 ? r[nr - 1] : 0f;
        double step = (last + span / 2.0) / (m - 1);
        for (int k = 0; k < mi; k++) r[nr + k] = (float)(last - step * k);
        return r;
    }

    /// <summary>"Waveform Generation 2D OCT Angles.vi"</summary>
    public static GalvoWaveform Generate2D(double periodMs, double samples, int repetitions, double amplitude,
        double phaseDeg, double offset, double tiltDeg)
    {
        double dt = periodMs / 1000.0 / samples;
        double th = tiltDeg / 180.0 * Math.PI;
        double ax = amplitude * Math.Sin(th);
        double ay = (-amplitude) * Math.Cos(th);
        var x = Sawtooth(samples, ax);
        var y = Sawtooth(samples, ay);
        int n = Math.Abs(RoundNearest(samples * (phaseDeg / 360.0)));
        var xr = Rotate(x, n);
        var yr = Rotate(y, n);
        float off = (float)offset;
        for (int i = 0; i < yr.Length; i++) yr[i] = yr[i] + off;
        return new GalvoWaveform { Dt = dt, Ch0 = Repeat(yr, repetitions), Ch1 = Repeat(xr, repetitions) };
    }

    /// <summary>Linear map min -> -1, max -> +1 (NI "Scale 1D" with its automatic offset/scale).</summary>
    static float[] Normalize(float[] u)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (var v in u) { if (v < min) min = v; if (v > max) max = v; }
        double off = (max + min) / 2, scale = (max - min) / 2;
        var r = new float[u.Length];
        for (int i = 0; i < u.Length; i++) r[i] = (float)((u[i] - off) / scale);
        return r;
    }

    /// <summary>"Waveform Generation v3.vi" (3D OCT raster).</summary>
    /// <param name="cycles">"# of cycles 1": B-scans (slow-axis steps) per volume.</param>
    /// <param name="repetitions">"# of repetitions 1": B-scans per position.</param>
    /// <param name="volumes">"# of Volumes": how often the whole volume is repeated.</param>
    public static GalvoWaveform Generate3D(double periodMs, double samples, int cycles, int repetitions, int volumes,
        double amplitude1, double amplitude2, double phase1Deg, double phase2Deg, double offset1, double offset2,
        double tiltDeg)
    {
        double dt = periodMs / 1000.0 / samples;
        double th = tiltDeg / 180.0 * Math.PI;
        double sin = Math.Sin(th), cos = Math.Cos(th);

        var un = Normalize(Sawtooth(samples, 1.0));
        int len = un.Length;
        var pathA = new float[len];   // second channel: (A2/2) * u * sin
        var pathB = new float[len];   // first channel : (-A1/2) * u * cos
        for (int i = 0; i < len; i++)
        {
            pathA[i] = (float)((amplitude2 / 2.0) * un[i] * sin);
            pathB[i] = (float)((-amplitude1 / 2.0) * un[i] * cos);
        }
        pathA = Rotate(pathA, RoundNearest(phase2Deg / 360.0 * len));
        pathB = Rotate(pathB, RoundNearest(phase1Deg / 360.0 * len));
        pathA = Repeat(pathA, repetitions);
        pathB = Repeat(pathB, repetitions);

        // slow-axis staircase, one block per B-scan position
        double stepB = amplitude1 * sin / (cycles - 1);
        double offB = amplitude1 * sin / 2.0;
        double stepA = amplitude2 * cos / (cycles - 1);
        double offA = cos * (amplitude2 / 2.0);
        int blk = pathA.Length;
        var chB = new float[cycles * blk];
        var chA = new float[cycles * blk];
        for (int c = 0; c < cycles; c++)
            for (int t = 0; t < blk; t++)
            {
                chB[c * blk + t] = (float)(pathB[t] + (c * stepB - offB));
                chA[c * blk + t] = (float)(pathA[t] + (c * stepA - offA));
            }
        chB = Repeat(chB, volumes);
        chA = Repeat(chA, volumes);
        float o1 = (float)offset1, o2 = (float)offset2;
        for (int i = 0; i < chB.Length; i++) { chB[i] += o1; chA[i] += o2; }
        return new GalvoWaveform { Dt = dt, Ch0 = chB, Ch1 = chA };
    }

    /// <summary>"Waveform Generation OCE.vi" (stepped positions, 2D OCE).</summary>
    public static GalvoWaveform GenerateOce(double periodMs, double samples, int positions, double bScansPerPosition,
        double amplitude, double offsetX, double tiltDeg)
    {
        double dt = periodMs / 1000.0 / samples;
        double th = tiltDeg / 180.0 * Math.PI;
        double s1 = Math.Sin(th) * amplitude;                    // second channel span
        double s0 = -Math.Cos(th) * (amplitude / 1.2);           // first channel span
        int block = (int)(samples * bScansPerPosition);
        var ch0 = new float[positions * block];
        var ch1 = new float[positions * block];
        float h1 = (float)(s1 / 2.0), h0 = (float)(s0 / 2.0), ox = (float)offsetX;
        for (int i = 0; i < positions; i++)
        {
            float v1 = (float)(i * (s1 / positions)) - h1;
            float v0 = ((float)(i * (s0 / positions)) - h0) + ox;
            for (int t = 0; t < block; t++) { ch1[i * block + t] = v1; ch0[i * block + t] = v0; }
        }
        return new GalvoWaveform { Dt = dt, Ch0 = ch0, Ch1 = ch1 };
    }

    /// <summary>"Waveform Generation 3D SW.vi" (3D OCE raster of stepped X lines).</summary>
    public static GalvoWaveform Generate3DSw(double samplesPerMScan, double periodMsPerMScan, double ampX, double offX,
        double ampY, double offY, double pointsX, double pointsY)
    {
        int nx = (int)pointsX, ny = (int)pointsY, s = (int)samplesPerMScan;
        double dt = periodMsPerMScan / samplesPerMScan / 1000.0;
        var xLine = new float[nx * s];
        for (int i = 0; i < nx; i++)
        {
            float v = (float)(i * (-ampX / nx) - (-ampX / 2.0));
            float vo = (float)(v + offX);
            for (int t = 0; t < s; t++) xLine[i * s + t] = vo;
        }
        var x = new float[ny * xLine.Length];
        var y = new float[ny * xLine.Length];
        for (int j = 0; j < ny; j++)
        {
            float yv = (float)((float)(j * (ampY / ny) - ampY / 2.0) + offY);
            for (int k = 0; k < xLine.Length; k++)
            {
                x[j * xLine.Length + k] = xLine[k];
                y[j * xLine.Length + k] = yv;
            }
        }
        return new GalvoWaveform { Dt = dt, Ch0 = x, Ch1 = y };
    }
}
