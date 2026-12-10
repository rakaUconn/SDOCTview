using System.Globalization;

namespace SdOct.Core.Hardware;

/// <summary>
/// C# port of IMAQ_init_Octoplus_camera.vi + IMAQ Extract Buffer / ImageToArray: NI IMAQ frame grabber with an
/// externally triggered ring acquisition (one trigger per B-scan buffer) and the Octoplus serial command set.
/// </summary>
public sealed class OctoplusCamera : ICamera
{
    NiImaq.Session? _s;
    CameraConfig _cfg = new();
    const uint SerialTimeoutMs = 50000;

    public CameraInfo Start(CameraConfig config)
    {
        Stop();
        _cfg = config;
        var s = new NiImaq.Session();
        try
        {
            s.Open(config.InterfaceName);
            // the trigger must be configured before the acquisition window / buffer list (measured on the PCIe frame grabber:
            // configuring it afterwards makes imgSessionStartAcquisition fail with "buffer too small for minimum frame")
            // one external trigger per buffer (= per B-scan), rising edge
            s.ConfigureExternalTrigger(rising: true, timeoutMs: SerialTimeoutMs);
            s.SetAcquisitionWindow((uint)config.RawAlineSize, config.BScanWidth);

            // the frame grabber's memory (58 GB in the original) caps the number of buffers
            double bytes = 2.0 * config.BScanWidth * config.RawAlineSize * config.NumberOfBuffers;
            uint nbuf = config.NumberOfBuffers;
            if (bytes / 1e9 > 58) nbuf = (uint)(58e9 / 2 / config.BScanWidth / config.RawAlineSize);
            s.ConfigureRing(nbuf);


            // camera programming over the frame grabber's serial port
            double periodUs = 1.0 / config.CameraSpeedHz * 1e6;
            double exposure = config.ExposureTimeUs >= periodUs - 0.7 ? periodUs - 0.7 : config.ExposureTimeUs;
            var info = new CameraInfo { RawAlineSize = config.RawAlineSize, NumberOfBuffers = nbuf };

            s.SerialQuery("w sync 0\r", SerialTimeoutMs);
            info.TriggerMode = s.SerialQuery("r sync\r", SerialTimeoutMs);
            s.SerialQuery($"w tper {(uint)(periodUs * 100)}\r", SerialTimeoutMs);
            info.LinePeriodUs = ParseNumber(s.SerialQuery("r tper\r", SerialTimeoutMs)) / 100.0;
            s.SerialQuery($"w tint {(ushort)(exposure * 100)}\r", SerialTimeoutMs);
            info.ExposureTimeUs = ParseNumber(s.SerialQuery("r tint\r", SerialTimeoutMs)) / 100.0;
            s.SerialQuery("w mode 10256\r", SerialTimeoutMs);
            var mode = ParseNumber(s.SerialQuery("r mode\r", SerialTimeoutMs));
            info.OutputMode = ((long)mode).ToString("X");
            s.SerialQuery("w binn 0\r", SerialTimeoutMs);

            s.Start();
            _s = s;
            return info;
        }
        catch { s.Dispose(); throw; }
    }

    static double ParseNumber(string text)
    {
        var t = text.Trim('\r', '\n', ' ', '\0');
        int i = 0;
        while (i < t.Length && (char.IsDigit(t[i]) || t[i] == '.' || t[i] == '-')) i++;
        return double.TryParse(t[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    public long ExtractFrame(long bufferNumber, byte[] frame, int timeoutMs)
    {
        if (_s is null) return -1;
        try { return _s.Extract(bufferNumber, frame, _cfg.RawAlineSize, (int)_cfg.BScanWidth); }
        catch (NiException) { return -1; }   // timeout or acquisition stopped
    }

    public void Stop()
    {
        // IMAQ Stop.vi + IMAQ Close.vi (+ dispose of the buffers)
        try { _s?.Dispose(); } finally { _s = null; }
    }

    public void Dispose() => Stop();
}
