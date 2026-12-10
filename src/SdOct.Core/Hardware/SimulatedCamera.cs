namespace SdOct.Core.Hardware;

/// <summary>
/// Camera stand-in for development without the frame grabber: produces spectral fringes of a few synthetic layers
/// (one of them tilted across the B-scan) paced at the B-scan rate.
/// </summary>
public sealed class SimulatedCamera : ICamera
{
    readonly double[] _spectrum;
    CameraConfig _cfg = new();
    readonly Random _rnd = new(1);
    DateTime _next;
    double _periodMs;
    long _counter;

    public SimulatedCamera(double[]? spectrum = null)
    {
        if (spectrum is { Length: > 0 }) _spectrum = spectrum;
        else
        {
            _spectrum = new double[2048];
            for (int i = 0; i < _spectrum.Length; i++) _spectrum[i] = 720 + 170.0 * i / (_spectrum.Length - 1);
        }
    }

    public CameraInfo Start(CameraConfig config)
    {
        _cfg = config;
        _periodMs = config.BScanWidth / (config.CameraSpeedHz / 1000.0);
        _next = DateTime.UtcNow;
        _counter = 0;
        return new CameraInfo
        {
            TriggerMode = "0", OutputMode = "2810", RawAlineSize = config.RawAlineSize,
            LinePeriodUs = 1e6 / config.CameraSpeedHz, ExposureTimeUs = config.ExposureTimeUs,
            NumberOfBuffers = config.NumberOfBuffers,
        };
    }

    public long ExtractFrame(long bufferNumber, byte[] frame, int timeoutMs)
    {
        var wait = _next - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) Thread.Sleep(wait);
        _next = DateTime.UtcNow.AddMilliseconds(_periodMs);

        int w = _cfg.RawAlineSize, h = (int)_cfg.BScanWidth;
        double phase0 = _counter++ * 0.02;
        for (int y = 0; y < h; y++)
        {
            double tilted = 120 + 80.0 * y / h;                  // um, slanted surface
            double flat = 260;                                    // um, flat layer
            for (int x = 0; x < w; x++)
            {
                double k = 2 * Math.PI / (_spectrum[x % _spectrum.Length] / 1000.0);
                double v = 110 + 40 * Math.Cos(2 * k * tilted + phase0) + 25 * Math.Cos(2 * k * flat) + _rnd.Next(-3, 4);
                frame[y * w + x] = (byte)Math.Clamp(v, 0, 255);
            }
        }
        return bufferNumber;
    }

    public void Stop() { }
    public void Dispose() { }
}
