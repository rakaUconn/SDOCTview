namespace SdOct.Core.Scan;

public enum ScanMode : ushort { Oct2D = 0, Oct3D = 1, Oce2D = 2, Oce3D = 3 }
public enum GalvoDisplay : uint { Blank = 0, XAxis = 1, YAxis = 2 }

/// <summary>Front-panel controls that feed Galvo_Init.vi.</summary>
public sealed class ScanSettings
{
    public ScanMode Mode { get; set; } = ScanMode.Oct2D;
    public uint BScanWidth { get; set; } = 1000;                 // A-lines per B-scan
    public uint CameraSpeedHz { get; set; } = 50000;
    public int BScansPerVolume { get; set; } = 1;
    public int BScansPerPosition { get; set; } = 1;
    public double AmplitudeX { get; set; } = 4;
    public double AmplitudeY { get; set; } = 0;
    public double OffsetX { get; set; } = 0;
    public double OffsetY { get; set; } = 0;
    public bool AxesSwapped { get; set; }
    public double GalvoPhase { get; set; } = 350;               // degrees
    public double GalvoDelayMs { get; set; } = 2;
    public byte Oce3DXPoints { get; set; } = 11;
    public byte Oce3DYPoints { get; set; } = 11;
    public double TiltAngleDeg { get; set; } = 0;
    public uint Volumes { get; set; } = 1;
    /// <summary>Phase of the second axis (constant "Phase Y" in Galvo_Init.vi).</summary>
    public double PhaseY { get; set; } = 0;

    public ScanSettings Clone() => (ScanSettings)MemberwiseClone();
}

/// <summary>Everything Galvo_Init.vi computes before touching DAQmx.</summary>
public sealed class ScanPlan
{
    public GalvoWaveform Waveform = new();
    /// <summary>Samples per B-scan cycle (ceil of the 2083 node in the VI).</summary>
    public int SamplesPerCycle;
    public double BScanPeriodMs;
    public double SampleClockRate;
    public double CounterFrequencyHz;
    public double TotalBScans;
    public GalvoWaveform ChannelsAsWritten = new();   // after the "Axes Swapped?" selection
}

public static class ScanPlanner
{
    public static ScanPlan Plan(ScanSettings s, double daqmxCoercedRate = double.NaN)
    {
        // Galvo_Init takes these controls as single precision
        double ampX = (float)s.AmplitudeX, ampY = (float)s.AmplitudeY, offX = (float)s.OffsetX, offY = (float)s.OffsetY;
        double delay = (float)s.GalvoDelayMs, tilt = (float)s.TiltAngleDeg;
        double nx = (float)s.Oce3DXPoints, ny = (float)s.Oce3DYPoints;

        double perLineMs = 1.0 / (s.CameraSpeedHz / 1000.0);       // 2182
        double t0 = perLineMs * s.BScanWidth;                       // 2190: acquisition time of one B-scan (ms)
        double t = t0 + delay;                                      // 2059: B-scan period (ms)
        int n = (int)Math.Ceiling(t / t0 * s.BScanWidth);           // 2095
        double rate = 1000.0 / t * n;                               // 3769

        GalvoWaveform wf;
        double total = 0;
        switch (s.Mode)
        {
            default:
            case ScanMode.Oct2D:
                wf = GalvoWaveforms.Generate2D(t, n, s.BScansPerPosition, ampX, s.GalvoPhase, offX, tilt);
                break;
            case ScanMode.Oct3D:
            {
                int bpv = s.BScansPerVolume;
                int cycles = (ampY == 0 && bpv == 1) ? 2 : bpv;
                double amp2 = (bpv - 1 == 0) ? 0 : 1.61 * ampY;
                wf = GalvoWaveforms.Generate3D(t, n, cycles, s.BScansPerPosition, (int)s.Volumes,
                    t / t0 * ampX, amp2, s.GalvoPhase, s.PhaseY, offX, offY, tilt);
                total = s.Volumes * ((double)s.BScansPerPosition * bpv);
                break;
            }
            case ScanMode.Oce2D:
                wf = GalvoWaveforms.GenerateOce(t, n, s.BScansPerVolume, s.BScansPerPosition, ampX / 0.785, offX, tilt);
                total = (double)s.BScansPerPosition * s.BScansPerVolume;
                break;
            case ScanMode.Oce3D:
                wf = GalvoWaveforms.Generate3DSw(n, t, ampX, offX, ampY, offY, nx, ny);
                total = nx * ny;
                break;
        }

        var written = s.AxesSwapped ? new GalvoWaveform { Dt = wf.Dt, Ch0 = wf.Ch1, Ch1 = wf.Ch0 } : wf;
        double actualRate = double.IsNaN(daqmxCoercedRate) ? rate : daqmxCoercedRate;
        return new ScanPlan
        {
            Waveform = wf, ChannelsAsWritten = written, SamplesPerCycle = n, BScanPeriodMs = t,
            SampleClockRate = rate, CounterFrequencyHz = actualRate / n, TotalBScans = total,
        };
    }
}
