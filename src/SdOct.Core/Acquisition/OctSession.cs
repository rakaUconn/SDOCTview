using System.Collections.Concurrent;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Oct;
using SdOct.Core.Processing;
using SdOct.Core.Scan;
using SdOct.Core.Spectrum;

namespace SdOct.Core.Acquisition;

/// <summary>Front-panel state of the main VI that is not a pure scan parameter.</summary>
public sealed class OctSettings
{
    public ScanSettings Scan { get; set; } = new();
    public string InterfaceName { get; set; } = "img0";
    public double ExposureTimeUs { get; set; } = 100;
    public uint NumberOfBuffers { get; set; } = 3;
    public OctSystemType SystemType { get; set; } = OctSystemType.Normal;
    /// <summary>Window over the k-linear samples. Hamming and the band option need the GPU; the OCTLib CPU path treats Hamming as Hann.</summary>
    public WindowType Window { get; set; } = WindowType.Hann;
    public bool Hanning { get => Window != WindowType.None; set => Window = value ? WindowType.Hann : WindowType.None; }
    /// <summary>Apply the window inside the lit k band only (centre / half width: <see cref="DispersionCenter"/> / <see cref="DispersionHalfWidth"/>), zero elsewhere.</summary>
    public bool WindowBandOnly { get; set; }
    /// <summary>Spectral shaping (GPU): fringe weighted by (Smax / S)^strength per camera pixel.</summary>
    public bool ShapingEnabled { get; set; }
    public double ShapingStrength { get; set; } = 1.0;
    /// <summary>"a-scan type": false = LINEAR FFT, true = DB FFT.</summary>
    public bool Decibel { get; set; } = true;
    public bool BackgroundSubtraction { get; set; }
    public bool PhaseCorrection { get; set; }
    public int CalibrationDepthLevel { get; set; }
    public ImageProcessing ImageProcessing { get; set; } = ImageProcessing.None;
    public int CellHeight { get; set; } = 2;
    public int CellWidth { get; set; } = 2;
    public double IntensityMax { get; set; } = 80;
    public double IntensityMin { get; set; } = 20;
    public string SpectrumPath { get; set; } = "";
    public int RawAlineSize { get; set; } = 2048;
    /// <summary>
    /// Spectrometer calibration supplied by the vendor (".txt" k-linear pixel map or the ".docx" calibration report with the wavelength
    /// polynomial). Empty = use <see cref="SpectrumPath"/>. Only for <see cref="OctSystemType.Normal"/>.
    /// </summary>
    public string VendorCalibrationPath { get; set; } = "";
    /// <summary>Numerical dispersion compensation (GPU): phase A2 x^2 + A3 x^3, x = (sample - Center) / HalfWidth over the k-linear samples.</summary>
    public bool DispersionEnabled { get; set; }
    public double DispersionA2 { get; set; }
    public double DispersionA3 { get; set; }
    public double DispersionCenter { get; set; } = 1024;
    public double DispersionHalfWidth { get; set; } = 1024;
    /// <summary>Use the CUDA reconstruction (sdoctgpu.dll) for the B-scan display when it can do the requested processing.</summary>
    public bool UseGpu { get; set; } = true;
    /// <summary>Live en-face view (GPU): every B-scan of a continuously scanned 3D volume is projected along depth.</summary>
    public bool LiveEnFace { get; set; }
    public EnFaceProjection LiveProjection { get; set; } = EnFaceProjection.Mean;
    public int LiveDepthStart { get; set; } = 50;
    public int LiveDepthEnd { get; set; } = 400;

    public OctSettings Clone()
    {
        var c = (OctSettings)MemberwiseClone();
        c.Scan = Scan.Clone();
        return c;
    }
}

/// <summary>One processed B-scan handed to the UI. Arrays are row-major [A-line][depth] and owned by the receiver.</summary>
public sealed class FrameResult
{
    public long Index;
    public int Alines, Depth;
    public float[] Intensity = Array.Empty<float>();
    public float[] Phase = Array.Empty<float>();
    public double[] Re = Array.Empty<double>();
    public double[] Im = Array.Empty<double>();
    public float[] Image = Array.Empty<float>();      // Doppler / variance / contrast
    public int ImageRows, ImageCols;
    public short[] Raw = Array.Empty<short>();         // fringe data after background handling
    public bool EngineOk;
    public bool NewBuffers;
    public int QueueLength;
}

/// <summary>Image of the live en-face view: row = B-scan (slow axis position), column = A-line (3D OCT) or X step (3D OCE).</summary>
public sealed class LiveEnFaceFrame
{
    public int Rows, Cols, CurrentRow;
    public long Volume;
    public float[] Data = Array.Empty<float>();
    public double GpuMsPerFrame;
    public long Processed, Dropped;
    public bool IsOce;
}

public sealed class SaveOptions
{
    public string Directory { get; set; } = "";
    /// <summary>Write nothing ("Dummy Save Button"): only acquire and process.</summary>
    public bool Dummy { get; set; }
    public int EnFaceDepthStart { get; set; } = 50;
    public int EnFaceDepthEnd { get; set; } = 400;
    /// <summary>3D OCE: the two phase-profile cursors (A-line indices) that delimit the time window.</summary>
    public int OceCursorA { get; set; } = 100;
    public int OceCursorB { get; set; } = 300;
    /// <summary>3D OCE: surface search window (the VI uses start 50, length 400).</summary>
    public int OceDepthStart { get; set; } = 50;
    public int OceDepthLength { get; set; } = 400;
}

/// <summary>En-face image built while saving a volume (3D OCT: mean intensity; 3D OCE: peak intensity and phase).</summary>
public sealed class EnFaceData
{
    public int Rows, Cols;
    /// <summary>[row*Cols+col]. 3D OCT: row = B-scan, col = A-line. 3D OCE: row = Y step, col = X step.</summary>
    public byte[] Intensity = Array.Empty<byte>();
    /// <summary>3D OCE only: minimum unwrapped phase of the time window (radians).</summary>
    public double[]? Phase;
    public bool IsOce;
    public int Completed;
}

public sealed class SaveProgress
{
    public int Acquired, Saved, Total;
}

/// <summary>
/// Orchestration of the main VI: galvo/counter tasks, camera, an acquisition (producer) loop and a processing
/// (consumer) loop, and the save procedure. Mirrors the producer/consumer queue structure of the diagram.
/// </summary>
public sealed class OctSession : IDisposable
{
    readonly IGalvoDriver _galvo;
    readonly ICamera _camera;
    readonly OctEngine _engine = new();
    readonly object _gate = new();

    OctSettings _settings = new();
    double[] _spectrum = Array.Empty<double>();
    double[]? _pixelMap;
    float[]? _shape;
    public VendorCalibration? Vendor { get; private set; }
    byte[]? _background;
    volatile bool _captureBackground;
    volatile byte[]? _lastFrame;
    volatile bool _stopAcq;
    Thread? _acqThread, _procThread;
    CancellationTokenSource? _cts;
    ConcurrentQueue<byte[]> _liveQueue = new();
    readonly SemaphoreSlim _liveSignal = new(0);

    public ScanPlan? Plan { get; private set; }
    public CameraInfo? CameraInfo { get; private set; }
    public bool Running { get; private set; }
    /// <summary>Frames taken from the camera / frames dropped by the "flush queue" step since Start.</summary>
    public long AcquiredFrames { get; private set; }
    public long DroppedFrames { get; private set; }
    public byte[]? BackgroundFringe => _background;

    public event Action<FrameResult>? FrameReady;
    public event Action<Exception>? Error;
    public event Action<SaveProgress>? SaveProgressChanged;
    public event Action<EnFaceData>? EnFaceChanged;
    public event Action<LiveEnFaceFrame>? LiveEnFaceChanged;
    /// <summary>Text of the last GPU problem (the session then falls back to the CPU path); null when fine.</summary>
    public string? GpuStatus { get; private set; }

    // GPU state
    GpuReconstructor? _gpuDisp, _gpuLive;
    long _cfgVersion = 1, _dispApplied, _liveApplied;
    BlockingCollection<(long n, byte[] frame)>? _liveEnFaceQueue;
    Thread? _enfaceThread;
    float[] _liveImage = Array.Empty<float>();
    int _liveRows, _liveCols;
    long _liveVolume, _liveDropped, _liveProcessed;
    long _liveResetVersion, _liveAppliedReset;

    public OctSession(IGalvoDriver galvo, ICamera camera)
    {
        _galvo = galvo;
        _camera = camera;
    }

    public OctSettings Settings => _settings;

    // -------------------------------------------------------------------------------------------------- live mode

    public void Start(OctSettings settings)
    {
        lock (_gate)
        {
            if (Running) StopLocked();
            _settings = settings.Clone();
            LoadSpectrum();
            InitializeHardware();
            StartThreads();
            Running = true;
        }
    }

    public void Stop()
    {
        lock (_gate) StopLocked();
    }

    /// <summary>Value-change event of the scan controls: stop tasks, rebuild waveforms, restart (event case 1).</summary>
    public void UpdateScan(ScanSettings scan)
    {
        lock (_gate)
        {
            var s = _settings.Clone();
            s.Scan = scan.Clone();
            bool was = Running;
            StopLocked();
            _settings = s;
            if (was) { InitializeHardware(); StartThreads(); Running = true; }
        }
    }

    /// <summary>"Exposure Time (µs): Value Change": restart only the camera.</summary>
    public void UpdateExposure(double exposureUs)
    {
        lock (_gate)
        {
            _settings.ExposureTimeUs = exposureUs;
            if (!Running) return;
            if (_settings.LiveEnFace)
            {
                // the live en-face image maps buffer numbers to scan positions, so galvo and camera must restart together
                StopLocked();
                InitializeHardware(5); StartThreads(); Running = true;
                return;
            }
            _stopAcq = true;
            _acqThread?.Join();
            _camera.Stop();
            CameraInfo = _camera.Start(MakeCameraConfig(buffers: 5));
            _stopAcq = false;
            _acqThread = new Thread(AcquisitionLoop) { IsBackground = true, Name = "OCT acquisition" };
            _acqThread.Start();
        }
    }

    /// <summary>Processing parameters can change at any time without touching the hardware.</summary>
    public void UpdateProcessing(Action<OctSettings> change)
    {
        lock (_gate) { change(_settings); _cfgVersion++; _liveResetVersion++; }
    }

    public void CaptureBackground() => _captureBackground = true;

    public void SetBackground(byte[]? background) { _background = background; _cfgVersion++; }

    void LoadSpectrum()
    {
        _spectrum = Array.Empty<double>();
        _pixelMap = null;
        Vendor = null;
        if (_settings.SystemType != OctSystemType.Normal) return;
        if (!string.IsNullOrWhiteSpace(_settings.VendorCalibrationPath))
        {
            Vendor = VendorCalibration.Load(_settings.VendorCalibrationPath);
            if (Vendor.Kind == VendorCalibrationKind.PixelMap) _pixelMap = Vendor.PixelMap;
            else _spectrum = Vendor.WavelengthPerPixel(_settings.RawAlineSize);
        }
        else if (File.Exists(_settings.SpectrumPath))
            _spectrum = SpectrumFile.Read(_settings.SpectrumPath);
    }

    CameraConfig MakeCameraConfig(uint buffers) => new()
    {
        InterfaceName = _settings.InterfaceName,
        BScanWidth = _settings.Scan.BScanWidth,
        CameraSpeedHz = _settings.Scan.CameraSpeedHz,
        ExposureTimeUs = _settings.ExposureTimeUs,
        NumberOfBuffers = buffers,
        RawAlineSize = _settings.RawAlineSize,
    };

    void InitializeHardware(uint buffers = 3)
    {
        // order of the main VI: Galvo_Init -> start galvo task -> IMAQ init (starts acquisition) -> start counter task
        Plan = _galvo.Initialize(_settings.Scan);
        _galvo.StartGalvoTask();
        CameraInfo = _camera.Start(MakeCameraConfig(buffers));
        _galvo.StartCounterTask();
    }

    void StopHardware()
    {
        _galvo.Stop();      // DAQmx Stop Task + Clear Task (galvo and counter)
        _camera.Stop();     // IMAQ Stop + Close
    }

    void StartThreads()
    {
        _cts = new CancellationTokenSource();
        _stopAcq = false;
        _liveQueue = new ConcurrentQueue<byte[]>();
        _acqThread = new Thread(AcquisitionLoop) { IsBackground = true, Name = "OCT acquisition" };
        _procThread = new Thread(() => ProcessingLoop(_cts.Token)) { IsBackground = true, Name = "OCT processing" };
        _liveEnFaceQueue = new BlockingCollection<(long, byte[])>(16);
        _enfaceThread = new Thread(() => LiveEnFaceLoop(_cts.Token)) { IsBackground = true, Name = "OCT live en-face (GPU)" };
        _acqThread.Start();
        _procThread.Start();
        _enfaceThread.Start();
    }

    void StopLocked()
    {
        if (!Running && _cts is null) { StopHardware(); return; }
        _stopAcq = true;
        _cts?.Cancel();
        _liveSignal.Release();
        _procThread?.Join(2000);
        _enfaceThread?.Join(2000);
        _gpuDisp?.Dispose(); _gpuDisp = null;
        _gpuLive?.Dispose(); _gpuLive = null;
        _liveEnFaceQueue?.Dispose(); _liveEnFaceQueue = null;
        _dispApplied = _liveApplied = 0;
        // closing the hardware unblocks a pending buffer examine
        StopHardware();
        _acqThread?.Join(2000);
        _cts?.Dispose();
        _cts = null;
        Running = false;
    }

    void AcquisitionLoop()
    {
        long bufferNumber = 0;
        int w = _settings.RawAlineSize, h = (int)_settings.Scan.BScanWidth;
        try
        {
            while (!_stopAcq)
            {
                var frame = new byte[w * h];
                long actual = _camera.ExtractFrame(bufferNumber, frame, 5000);
                if (actual < 0) { if (_stopAcq) break; Thread.Sleep(5); continue; }
                bufferNumber = actual + 1;
                AcquiredFrames++;
                if (_settings.LiveEnFace && _liveEnFaceQueue is { IsAddingCompleted: false } q && !q.TryAdd((actual, frame)))
                    Interlocked.Increment(ref _liveDropped);
                _liveQueue.Enqueue(frame);
                _liveSignal.Release();
            }
        }
        catch (Exception ex) { if (!_stopAcq) Error?.Invoke(ex); }
    }

    void ProcessingLoop(CancellationToken ct)
    {
        long index = 0;
        short[]? i16 = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                _liveSignal.Wait(ct);
                if (!_liveQueue.TryDequeue(out var frame)) continue;
                // "Flush Queue": only the newest frame is processed so that the display keeps up with the camera
                int pending = 0;
                while (_liveQueue.Count > 0 && _liveQueue.TryDequeue(out var newer)) { frame = newer; pending++; }
                for (int k = 0; k < pending; k++) _liveSignal.Wait(0);
                DroppedFrames += pending;

                OctSettings s;
                lock (_gate) s = _settings;
                int w = s.RawAlineSize, h = (int)s.Scan.BScanWidth;
                _lastFrame = frame;
                if (_captureBackground) { _background = BackgroundTools.Capture(frame, w, h); _captureBackground = false; _cfgVersion++; }
                if (i16 is null || i16.Length != w * h) i16 = new short[w * h];
                BackgroundTools.ToInt16(frame, s.BackgroundSubtraction ? _background : null, w, h, i16);

                FrameResult fr;
                if (!TryGpuBScan(s, frame, i16, w, h, ++index, out fr))
                {
                    var res = RunEngine(s, i16, w, h);
                    fr = ToFrameResult(res, i16, index);
                }
                fr.QueueLength = _liveQueue.Count;
                FrameReady?.Invoke(fr);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Error?.Invoke(ex); }
    }

    // ------------------------------------------------------------------------------------------------ GPU paths

    /// <summary>Applies calibration, background and dispersion settings to a reconstructor.</summary>
    void ConfigureGpu(GpuReconstructor g, OctSettings s)
    {
        if (_pixelMap is not null) g.SetPixelMap(_pixelMap, s.Window, s.Decibel);
        else g.SetCalibration(s.SystemType == OctSystemType.Normal && _spectrum.Length >= s.RawAlineSize ? _spectrum : null, s.Window, s.Decibel);
        g.SetWindow(s.Window, s.WindowBandOnly, s.DispersionCenter, s.DispersionHalfWidth);
        g.SetShaping(s.ShapingEnabled ? _shape : null);
        g.SetBackground(s.BackgroundSubtraction ? _background : null);
        g.SetDispersion(s.DispersionEnabled, (float)s.DispersionA2, (float)s.DispersionA3, (float)s.DispersionCenter, (float)s.DispersionHalfWidth);
    }

    /// <summary>
    /// Finds the lit part of the spectrum in the newest frame and stores its centre / half width (in k-linear samples) for the band window
    /// and the dispersion compensation. Returns it, or null when no frame has arrived yet.
    /// </summary>
    public DispersionParameters? DetectLitBand()
    {
        var frame = _lastFrame;
        if (frame is null) return null;
        OctSettings s;
        lock (_gate) s = _settings.Clone();
        int n = s.RawAlineSize, alines = (int)s.Scan.BScanWidth;
        var (lo, hi) = SpectrumCalibrator.DetectIlluminatedRange(frame, alines, n, 0.1, 0);
        var geo = DispersionEstimator.Geometry(n, lo, hi, _pixelMap, s.SystemType == OctSystemType.Normal ? _spectrum : null);
        UpdateProcessing(c => { c.DispersionCenter = geo.Center; c.DispersionHalfWidth = geo.HalfWidth; });
        return geo;
    }

    /// <summary>Recomputes the shaping weights from the newest frame (or the stored background when background subtraction is on).</summary>
    public void UpdateShaping()
    {
        var frame = _lastFrame ?? throw new InvalidOperationException("No frame yet - start the acquisition first.");
        OctSettings s;
        lock (_gate) s = _settings.Clone();
        var env = SpectralShaping.Envelope(frame, (int)s.Scan.BScanWidth, s.RawAlineSize, s.BackgroundSubtraction ? _background : null);
        _shape = SpectralShaping.Weights(env, s.ShapingStrength);
        UpdateProcessing(_ => { });            // new configuration version
    }

    /// <summary>
    /// "Dispersion comp." button: estimate the dispersion phase from the newest frame (a mirror or other strong thin reflector works best),
    /// then switch compensation on with the result. Runs on the GPU and takes about a second.
    /// </summary>
    public DispersionResult EstimateDispersion(CancellationToken ct = default, int minDepthBin = 12, int maxDepthBin = int.MaxValue, double a2Range = 60, double a3Range = 30, DispersionMetric metric = DispersionMetric.Sharpness, bool gated = false)
    {
        var frame = _lastFrame ?? throw new InvalidOperationException("No frame yet - start the acquisition first.");
        OctSettings s;
        lock (_gate) s = _settings.Clone();
        if (!GpuReconstructor.IsAvailable) throw new InvalidOperationException("Dispersion compensation needs the CUDA GPU.");
        int n = s.RawAlineSize, alines = (int)s.Scan.BScanWidth;
        var (lo, hi) = SpectrumCalibrator.DetectIlluminatedRange(frame, alines, n, 0.1, 0);
        var geo = DispersionEstimator.Geometry(n, lo, hi, _pixelMap, s.SystemType == OctSystemType.Normal ? _spectrum : null);
        var plain = s.Clone(); plain.DispersionEnabled = false; plain.Decibel = false;     // linear amplitude for the sharpness metric
        var res = gated
            ? DispersionEstimator.EstimateGated(frame, alines, n, g => ConfigureGpu(g, plain), geo, minDepthBin, maxDepthBin, a2Range: a2Range, a3Range: a3Range, ct: ct)
            : DispersionEstimator.Estimate(frame, alines, n, g => ConfigureGpu(g, plain), geo, minDepthBin, ct: ct, maxDepthBin: maxDepthBin, a2Range: a2Range, a3Range: a3Range, metric: metric);
        res.LitStart = lo; res.LitEnd = hi;
        UpdateProcessing(c =>
        {
            c.DispersionEnabled = true; c.DispersionA2 = res.Parameters.A2; c.DispersionA3 = res.Parameters.A3;
            c.DispersionCenter = res.Parameters.Center; c.DispersionHalfWidth = res.Parameters.HalfWidth;
        });
        return res;
    }

    /// <summary>Reconstruct the displayed B-scan on the GPU (intensity + phase only; Doppler, variance, contrast and phase calibration stay on OCTLib).</summary>
    bool TryGpuBScan(OctSettings s, byte[] frame, short[] i16, int w, int h, long index, out FrameResult fr)
    {
        fr = null!;
        if (!s.UseGpu || s.ImageProcessing != ImageProcessing.None || s.PhaseCorrection || !GpuReconstructor.IsAvailable) return false;
        if (s.SystemType == OctSystemType.Normal && _pixelMap is null && _spectrum.Length < w) return false;
        try
        {
            if (_gpuDisp is null || _gpuDisp.Alines != h || _gpuDisp.Depth != w / 2) { _gpuDisp?.Dispose(); _gpuDisp = new GpuReconstructor(w, h); _dispApplied = 0; }
            if (_dispApplied != _cfgVersion)
            {
                ConfigureGpu(_gpuDisp, s);
                _dispApplied = _cfgVersion;
            }
            int depth = w / 2;
            var inten = new float[h * depth]; var phase = new float[h * depth];
            var re = new float[h * depth]; var im = new float[h * depth];
            _gpuDisp.Process(frame, inten, phase, re, im, thresholdPhase: true,
                phaseThresholdMin: (float)s.IntensityMin, phaseThresholdMax: (float)s.IntensityMax);
            BackgroundTools.ToInt16(frame, s.BackgroundSubtraction ? _background : null, w, h, i16);
            fr = new FrameResult
            {
                Index = index, EngineOk = true, Alines = h, Depth = depth, Intensity = inten, Phase = phase,
                Re = Array.ConvertAll(re, v => (double)v), Im = Array.ConvertAll(im, v => (double)v), Raw = (short[])i16.Clone(),
            };
            GpuStatus = null;
            return true;
        }
        catch (Exception ex)
        {
            GpuStatus = "GPU path disabled: " + ex.Message;
            _gpuDisp?.Dispose(); _gpuDisp = null;
            lock (_gate) _settings.UseGpu = false;
            return false;
        }
    }

    /// <summary>Rows / columns / frames per volume of the live en-face image for the scan, or null when the mode has none.</summary>
    public static (int rows, int cols, int framesPerVolume, int repetitions, bool oce)? EnFaceGeometry(ScanSettings sc)
    {
        double ampY = (float)sc.AmplitudeY;
        switch (sc.Mode)
        {
            case ScanMode.Oct3D:
            {
                int cycles = (ampY == 0 && sc.BScansPerVolume == 1) ? 2 : sc.BScansPerVolume;
                int reps = Math.Max(sc.BScansPerPosition, 1);
                return (cycles, (int)sc.BScanWidth, cycles * reps, reps, false);
            }
            case ScanMode.Oce3D:
                return (sc.Oce3DYPoints, sc.Oce3DXPoints, sc.Oce3DXPoints * sc.Oce3DYPoints, 1, true);
            default: return null;
        }
    }

    /// <summary>Consumer of every acquired B-scan (no frame dropping): GPU projection along depth, one image row per B-scan.</summary>
    void LiveEnFaceLoop(CancellationToken ct)
    {
        var q = _liveEnFaceQueue;
        if (q is null) return;
        double msAcc = 0; long n = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long lastRaise = 0;
        try
        {
            foreach (var (number, frame) in q.GetConsumingEnumerable(ct))
            {
                OctSettings s;
                lock (_gate) s = _settings;
                if (!s.LiveEnFace || !GpuReconstructor.IsAvailable) continue;
                var geo = EnFaceGeometry(s.Scan);
                if (geo is null) continue;
                var (rows, cols, fpv, reps, oce) = geo.Value;
                int w = s.RawAlineSize, h = (int)s.Scan.BScanWidth;

                if (_gpuLive is null || _gpuLive.Alines != h || _gpuLive.Depth != w / 2) { _gpuLive?.Dispose(); _gpuLive = new GpuReconstructor(w, h); _liveApplied = 0; }
                if (_liveApplied != _cfgVersion)
                {
                    ConfigureGpu(_gpuLive, s);
                    _liveApplied = _cfgVersion;
                }
                if (_liveImage.Length != rows * cols || _liveRows != rows || _liveCols != cols || _liveResetVersion != _liveAppliedReset)
                {
                    _liveImage = new float[rows * cols]; _liveRows = rows; _liveCols = cols; _liveVolume = 0;
                    _liveAppliedReset = _liveResetVersion;
                }

                var line = new float[h];
                var t0 = sw.Elapsed.TotalMilliseconds;
                int depthEnd = Math.Min(s.LiveDepthEnd, w / 2);
                _gpuLive.Process(frame, null, enface: line, projection: s.LiveProjection, depthStart: s.LiveDepthStart, depthEnd: depthEnd);
                msAcc += sw.Elapsed.TotalMilliseconds - t0; n++;

                int idx = (int)(number % fpv), row, col0;
                if (oce)
                {
                    // one B-scan = one lateral position: average the depth projection over the A-lines (time series)
                    double m = 0; for (int a = 0; a < h; a++) m += line[a];
                    row = idx / cols; col0 = idx % cols;
                    _liveImage[row * cols + col0] = (float)(m / h);
                }
                else
                {
                    row = Math.Min(idx / reps, rows - 1);
                    Array.Copy(line, 0, _liveImage, row * cols, Math.Min(cols, h));
                    if (idx == fpv - 1) _liveVolume++;
                }
                _liveProcessed++;

                long now = sw.ElapsedMilliseconds;
                if (now - lastRaise >= 30)      // about 30 images/s are plenty for the screen
                {
                    lastRaise = now;
                    LiveEnFaceChanged?.Invoke(new LiveEnFaceFrame
                    {
                        Rows = rows, Cols = cols, CurrentRow = row, Volume = _liveVolume, Data = (float[])_liveImage.Clone(),
                        GpuMsPerFrame = n > 0 ? msAcc / n : 0, Processed = _liveProcessed, Dropped = Interlocked.Read(ref _liveDropped), IsOce = oce,
                    });
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            GpuStatus = "Live en-face stopped: " + ex.Message;
            Error?.Invoke(ex);
        }
    }

    BScanResult RunEngine(OctSettings s, short[] i16, int w, int h)
    {
        var es = new EngineSettings
        {
            AlineCount = h, RawAlineSize = w, Hanning = s.Hanning, Decibel = s.Decibel,
            PhaseCorrection = s.PhaseCorrection, CalibrationDepthLevel = s.CalibrationDepthLevel,
            ImageProcessing = s.ImageProcessing, CellHeight = s.CellHeight, CellWidth = s.CellWidth,
            IntensityMax = s.IntensityMax, IntensityMin = s.IntensityMin, Spectrum = _spectrum, PixelMap = _pixelMap,
        };
        return _engine.Process(s.SystemType, es, i16);
    }

    static FrameResult ToFrameResult(BScanResult r, short[] raw, long index)
    {
        var f = new FrameResult { Index = index, EngineOk = r.Status, NewBuffers = r.NewBuffersCreated, Alines = r.Alines, Depth = r.Depth };
        if (!r.Status) return f;
        f.Intensity = Array.ConvertAll(r.Intensity, v => (float)v);
        f.Phase = Array.ConvertAll(r.Phase, v => (float)v);
        f.Re = (double[])r.Re.Clone();
        f.Im = (double[])r.Im.Clone();
        if (r.Image.Length > 0) { f.Image = Array.ConvertAll(r.Image, v => (float)v); f.ImageRows = r.ImageRows; f.ImageCols = r.ImageCols; }
        f.Raw = (short[])raw.Clone();
        return f;
    }

    // -------------------------------------------------------------------------------------------------- save

    /// <summary>
    /// "Save Button: Mouse Up": stop live mode, re-plan the scan for a full volume, acquire every B-scan and write them
    /// as raw U8 frames "frameNNNNNNN.SDOCT.dat", then restart live mode. Blocks until finished.
    /// </summary>
    public SaveProgress Save(SaveOptions opt, CancellationToken cancel = default)
    {
        var progress = new SaveProgress();
        OctSettings s;
        bool wasRunning;
        lock (_gate) { s = _settings.Clone(); wasRunning = Running; StopLocked(); }

        int w = s.RawAlineSize, h = (int)s.Scan.BScanWidth;
        try
        {
            if (!opt.Dummy) Directory.CreateDirectory(opt.Directory);
            Plan = _galvo.Initialize(s.Scan);
            int total = Plan.TotalBScans > 0 ? (int)Plan.TotalBScans : Math.Max(s.Scan.BScansPerVolume * s.Scan.BScansPerPosition, 1);
            progress.Total = total;

            _galvo.StartGalvoTask();
            CameraInfo = _camera.Start(MakeCameraConfig(buffers: 3));
            _galvo.StartCounterTask();

            var queue = new BlockingCollection<(int idx, byte[] data)>(boundedCapacity: Math.Max(total, 1));
            var mode = s.Scan.Mode;
            EnFaceData? ef = null;
            if (mode == ScanMode.Oct3D) ef = new EnFaceData { Rows = total, Cols = h, Intensity = new byte[total * h] };
            else if (mode == ScanMode.Oce3D)
            {
                int nx = s.Scan.Oce3DXPoints, ny = s.Scan.Oce3DYPoints;
                ef = new EnFaceData { Rows = ny, Cols = nx, Intensity = new byte[nx * ny], Phase = new double[nx * ny], IsOce = true };
            }
            var writer = Task.Run(() =>
            {
                short[]? i16 = new short[w * h];
                GpuReconstructor? gpuSave = null;
                float[]? gI = null, gP = null;
                if (s.UseGpu && s.DispersionEnabled && GpuReconstructor.IsAvailable && s.ImageProcessing == ImageProcessing.None && !s.PhaseCorrection
                    && (s.SystemType != OctSystemType.Normal || _pixelMap is not null || _spectrum.Length >= w))
                {
                    gpuSave = new GpuReconstructor(w, h);
                    ConfigureGpu(gpuSave, s);
                    gI = new float[h * (w / 2)]; gP = new float[h * (w / 2)];
                }
                foreach (var (idx, data) in queue.GetConsumingEnumerable())
                {
                    if (!opt.Dummy)
                        File.WriteAllBytes(Path.Combine(opt.Directory, $"frame{idx:D7}.SDOCT.dat"), data);
                    if (ef is not null)
                    {
                        BackgroundTools.ToInt16(data, s.BackgroundSubtraction ? _background : null, w, h, i16);
                        BScanResult res;
                        if (gpuSave is not null)
                        {
                            gpuSave.Process(data, gI, gP);
                            res = new BScanResult { Status = true, Alines = h, Depth = w / 2, Intensity = Array.ConvertAll(gI!, v => (double)v), Phase = Array.ConvertAll(gP!, v => (double)v) };
                        }
                        else res = RunEngine(s, i16, w, h);
                        if (res.Status && !ef.IsOce)
                        {
                            int d0 = Math.Clamp(opt.EnFaceDepthStart, 0, res.Depth - 1), d1 = Math.Clamp(opt.EnFaceDepthEnd, d0 + 1, res.Depth);
                            for (int a = 0; a < h; a++)
                            {
                                double mean = 0;
                                for (int d = d0; d < d1; d++) mean += res.Intensity[a * res.Depth + d];
                                ef.Intensity[idx * h + a] = (byte)Math.Clamp(mean / (d1 - d0), 0, 255);
                            }
                        }
                        else if (res.Status && idx < ef.Intensity.Length)
                        {
                            var inten = Array.ConvertAll(res.Intensity, v => (float)v);
                            var ph = Array.ConvertAll(res.Phase, v => (float)v);
                            OceEnFace.Analyze(inten, ph, res.Alines, res.Depth, opt.OceCursorA, opt.OceCursorB,
                                opt.OceDepthStart, opt.OceDepthLength, out var iu8, out var minPh);
                            ef.Intensity[idx] = iu8; ef.Phase![idx] = minPh;   // frame idx = y*nx + x (X is the fast axis)
                        }
                        ef.Completed = idx + 1;
                        EnFaceChanged?.Invoke(ef);
                    }
                    progress.Saved = idx + 1;
                    SaveProgressChanged?.Invoke(progress);
                }
                gpuSave?.Dispose();
                if (ef is not null && !opt.Dummy)
                {
                    File.WriteAllBytes(Path.Combine(opt.Directory, ef.IsOce ? "enface_intensity.u8" : "enface.u8"), ef.Intensity);
                    if (ef.Phase is not null)
                        File.WriteAllBytes(Path.Combine(opt.Directory, "enface_phase.f64"),
                            ef.Phase.SelectMany(BitConverter.GetBytes).ToArray());
                }
            });

            int n = 0;
            long buffer = 0;
            while (n < total && !cancel.IsCancellationRequested)
            {
                var frame = new byte[w * h];
                long actual = _camera.ExtractFrame(buffer, frame, 50000);
                if (actual < 0) break;                      // timed out (the VI stops on a queue timeout / stop button)
                buffer = actual + 1;
                queue.Add((n, frame));
                progress.Acquired = ++n;
            }
            queue.CompleteAdding();
            writer.Wait();

            StopHardware();
            if (!opt.Dummy) WriteSidecarFiles(opt.Directory, s);
        }
        finally
        {
            StopHardware();
            if (wasRunning)
                lock (_gate) { InitializeHardware(); StartThreads(); Running = true; }
        }
        return progress;
    }

    void WriteSidecarFiles(string dir, OctSettings s)
    {
        if (_background is not null)
            File.WriteAllBytes(Path.Combine(dir, $"background_fringe.{s.RawAlineSize}.dat"), _background);
        if (_spectrum.Length > 0)
            File.WriteAllLines(Path.Combine(dir, "spectrum"), _spectrum.Select(v => v.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)));
        ConfigFile.Write(Path.Combine(dir, "imaq.cfg"), s, CameraInfo);
    }

    public void Dispose()
    {
        Stop();
        _galvo.Dispose();
        _camera.Dispose();
    }
}

/// <summary>INI-style acquisition record (the original used NI LVConfig "imaq.cfg").</summary>
public static class ConfigFile
{
    public static void Write(string path, OctSettings s, CameraInfo? cam)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[History]");
        sb.AppendLine($"This VI=SdOct.Core.OctSession");
        sb.AppendLine($"Date={DateTime.Now:O}");
        sb.AppendLine("[IMAQ]");
        sb.AppendLine($"Interface Name={s.InterfaceName}");
        sb.AppendLine($"Camera Speed (Hz)={s.Scan.CameraSpeedHz}");
        sb.AppendLine($"Exposure Time (us)={s.ExposureTimeUs.ToString(inv)}");
        sb.AppendLine($"BScan Width={s.Scan.BScanWidth}");
        sb.AppendLine($"RAW A-line size={s.RawAlineSize}");
        sb.AppendLine($"OCT System Type={s.SystemType}");
        sb.AppendLine($"MODE={s.Scan.Mode}");
        sb.AppendLine($"B-scans per volume={s.Scan.BScansPerVolume}");
        sb.AppendLine($"B-scans per position={s.Scan.BScansPerPosition}");
        sb.AppendLine($"# of Volumes={s.Scan.Volumes}");
        sb.AppendLine($"Amplitude X={s.Scan.AmplitudeX.ToString(inv)}");
        sb.AppendLine($"Amplitude Y={s.Scan.AmplitudeY.ToString(inv)}");
        sb.AppendLine($"Offset X={s.Scan.OffsetX.ToString(inv)}");
        sb.AppendLine($"Offset Y={s.Scan.OffsetY.ToString(inv)}");
        sb.AppendLine($"Axes Swapped={s.Scan.AxesSwapped}");
        sb.AppendLine($"Galvo Phase={s.Scan.GalvoPhase.ToString(inv)}");
        sb.AppendLine($"Galvo Delay (ms)={s.Scan.GalvoDelayMs.ToString(inv)}");
        sb.AppendLine($"Tilt Angle (deg)={s.Scan.TiltAngleDeg.ToString(inv)}");
        sb.AppendLine($"3D OCE X Points={s.Scan.Oce3DXPoints}");
        sb.AppendLine($"3D OCE Y Points={s.Scan.Oce3DYPoints}");
        if (cam is not null)
        {
            sb.AppendLine($"FP Line Period (us)={cam.LinePeriodUs.ToString(inv)}");
            sb.AppendLine($"FP Exposure Time (us)={cam.ExposureTimeUs.ToString(inv)}");
        }
        File.WriteAllText(path, sb.ToString());
    }
}
