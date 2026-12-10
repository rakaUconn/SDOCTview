using SdOct.Core.Hardware;
using SdOct.Core.Scan;

namespace SdOct.Core.Spectrum;

/// <summary>
/// Frame stream of the two spectrum tools: the galvos are parked (3D OCT mode, amplitude 0), the camera is triggered at the
/// B-scan rate and every frame (BScanWidth lines x RAW A-line size, U8) is delivered; slow consumers only see the newest frame
/// ("Flush Queue" in the VIs).
/// </summary>
public sealed class SpectrumFrameSource : IDisposable
{
    readonly IGalvoDriver _galvo;
    readonly ICamera _camera;
    Thread? _acq, _dispatch;
    volatile bool _stop;
    byte[]? _latest;
    readonly AutoResetEvent _signal = new(false);

    public CameraInfo? CameraInfo { get; private set; }
    public int RawAlineSize { get; private set; } = 2048;
    public int Alines { get; private set; }
    public long Acquired { get; private set; }
    public bool Running { get; private set; }

    public event Action<byte[]>? FrameReady;
    public event Action<Exception>? Error;

    public SpectrumFrameSource(IGalvoDriver galvo, ICamera camera)
    {
        _galvo = galvo;
        _camera = camera;
    }

    public void Start(uint cameraSpeedHz, double exposureUs, uint alines = 1000, string interfaceName = "img0", uint buffers = 5)
    {
        Stop();
        var scan = new ScanSettings
        {
            Mode = ScanMode.Oct3D, BScanWidth = alines, CameraSpeedHz = cameraSpeedHz,
            BScansPerVolume = 1, BScansPerPosition = 1, AmplitudeX = 0, AmplitudeY = 0, OffsetX = 0, OffsetY = 0, Volumes = 1,
        };
        try
        {
            _galvo.Initialize(scan);
            _galvo.StartGalvoTask();
            CameraInfo = _camera.Start(new CameraConfig
            {
                InterfaceName = interfaceName, BScanWidth = alines, CameraSpeedHz = cameraSpeedHz,
                ExposureTimeUs = exposureUs, NumberOfBuffers = buffers, RawAlineSize = RawAlineSize,
            });
            _galvo.StartCounterTask();
        }
        catch { _galvo.Stop(); _camera.Stop(); throw; }
        Alines = (int)alines;
        Acquired = 0;
        _stop = false;
        Running = true;
        _acq = new Thread(AcquireLoop) { IsBackground = true, Name = "Spectrum acquisition" };
        _dispatch = new Thread(DispatchLoop) { IsBackground = true, Name = "Spectrum dispatch" };
        _acq.Start(); _dispatch.Start();
    }

    void AcquireLoop()
    {
        long buffer = 0;
        try
        {
            while (!_stop)
            {
                var frame = new byte[RawAlineSize * Alines];
                long actual = _camera.ExtractFrame(buffer, frame, 5000);
                if (actual < 0) { if (_stop) break; Thread.Sleep(5); continue; }
                buffer = actual + 1;
                Acquired++;
                _latest = frame;
                _signal.Set();
            }
        }
        catch (Exception ex) { if (!_stop) Error?.Invoke(ex); }
    }

    void DispatchLoop()
    {
        while (!_stop)
        {
            _signal.WaitOne(200);
            var f = Interlocked.Exchange(ref _latest, null);
            if (f is null) continue;
            try { FrameReady?.Invoke(f); } catch (Exception ex) { Error?.Invoke(ex); }
        }
    }

    public void Stop()
    {
        if (!Running) return;
        _stop = true;
        _signal.Set();
        _dispatch?.Join(2000);
        _galvo.Stop();
        _camera.Stop();
        _acq?.Join(2000);
        Running = false;
    }

    public void Dispose() { Stop(); _galvo.Dispose(); _camera.Dispose(); }
}
