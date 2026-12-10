using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using SdOct.Core.Acquisition;
using SdOct.Core.Gpu;
using SdOct.Core.Hardware;
using SdOct.Core.Oct;
using SdOct.Core.Processing;
using SdOct.Core.Scan;

namespace SdOct.App;

public partial class MainWindow : Window
{
    OctSession? _session;
    double _dispCenter = 1024, _dispHalf = 1024;      // lit k range of the last dispersion estimate
    CancellationTokenSource? _saveCts;
    FrameResult? _last;
    uint[] _palette = Palettes.Grey();
    readonly uint[] _phasePalette = Palettes.Phase(PaletteScale.Linear);
    readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    int _fpsCount;
    bool _ready;
    int _curX = -1, _curY = -1;      // cursor on the intensity image (A-line, depth), set by clicking

    static readonly string DefaultSpectrum = @"C:\SDOCT_Octoplus[2021] Folder\LABVIEW CODES\new SDOCT codes [Octoplus] (2021)\subVIs\20211028_regular_spectrum_150.spectrum";

    public MainWindow()
    {
        InitializeComponent();
        SpectrumBox.Text = DefaultSpectrum;
        // this instrument has spectrometer C-02233: use its vendor calibration report by default when the copy in the project is found
        var vendorDefault = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "calibration", "vendor", "C-02233 Calibration Report.docx"));
        if (File.Exists(vendorDefault))
        {
            try
            {
                var vc = VendorCalibration.Load(vendorDefault);
                VendorBox.Text = vendorDefault;
                VendorInfo.Text = "Wavelength polynomial: " + vc.Description + " - replaces the spectrum file.";
            }
            catch { /* leave empty */ }
        }
        _ready = true;
        // "--demo-enface": simulated 3D OCT scan with the live en-face view (smoke test / demo)
        if (Environment.GetCommandLineArgs().Contains("--hw-enface"))
            Loaded += (_, _) =>
            {
                SimBox.IsChecked = false; ModeBox.SelectedIndex = 1; WidthBox.Text = "1000"; BpvBox.Text = "100"; ExposureBox.Text = "20";
                AmpYBox.Text = "1"; AmpXBox.Text = "1"; LiveEfBox.IsChecked = true; PaletteBox.SelectedIndex = 0; IntMinBox.Text = "14"; IntMaxBox.Text = "26";
                Start_Click(this, new RoutedEventArgs());
                ImageTabs.SelectedIndex = 4;
            };
        if (Environment.GetCommandLineArgs().Contains("--demo-enface"))
            Loaded += (_, _) =>
            {
                SimBox.IsChecked = true; ModeBox.SelectedIndex = 1; WidthBox.Text = "500"; BpvBox.Text = "60";
                AmpYBox.Text = "1"; AmpXBox.Text = "2"; LiveEfBox.IsChecked = true; PaletteBox.SelectedIndex = 1;
                Start_Click(this, new RoutedEventArgs());
                ImageTabs.SelectedIndex = 4;
            };
    }

    // ------------------------------------------------------------------ settings <-> controls

    static double D(TextBox b, double fallback = 0) =>
        double.TryParse(b.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    static int I(TextBox b, int fallback = 0) => (int)D(b, fallback);

    ScanSettings ReadScan() => new()
    {
        Mode = (ScanMode)ModeBox.SelectedIndex,
        BScanWidth = (uint)Math.Max(I(WidthBox, 1000), 2),
        CameraSpeedHz = (uint)Math.Max(I(SpeedBox, 50000), 1),
        BScansPerVolume = Math.Max(I(BpvBox, 1), 1),
        BScansPerPosition = Math.Max(I(BppBox, 1), 1),
        Volumes = (uint)Math.Max(I(VolBox, 1), 1),
        AmplitudeX = D(AmpXBox), OffsetX = D(OffXBox), AmplitudeY = D(AmpYBox), OffsetY = D(OffYBox),
        GalvoPhase = D(PhaseBox), GalvoDelayMs = D(DelayBox), TiltAngleDeg = D(TiltBox),
        Oce3DXPoints = (byte)Math.Clamp(I(OceXBox, 11), 1, 255), Oce3DYPoints = (byte)Math.Clamp(I(OceYBox, 11), 1, 255),
        AxesSwapped = SwapBox.IsChecked == true,
    };

    OctSettings ReadSettings() => new()
    {
        Scan = ReadScan(),
        InterfaceName = IfaceBox.Text,
        ExposureTimeUs = D(ExposureBox, 100),
        SystemType = (OctSystemType)SystemBox.SelectedIndex,
        SpectrumPath = SpectrumBox.Text,
        VendorCalibrationPath = VendorBox.Text,
        Decibel = AscanBox.SelectedIndex == 1,
        Window = (WindowType)Math.Max(WindowBox.SelectedIndex, 0), WindowBandOnly = WinBandBox.IsChecked == true,
        ShapingEnabled = ShapeBox.IsChecked == true, ShapingStrength = D(ShapeStrengthBox, 1),
        BackgroundSubtraction = BgSubBox.IsChecked == true,
        PhaseCorrection = PhaseCorrBox.IsChecked == true,
        CalibrationDepthLevel = I(CalBox),
        ImageProcessing = (ImageProcessing)ImgProcBox.SelectedIndex,
        CellHeight = Math.Max(I(CellHBox, 2), 1), CellWidth = Math.Max(I(CellWBox, 2), 1),
        IntensityMin = D(IntMinBox, 20), IntensityMax = D(IntMaxBox, 80),
        UseGpu = GpuBox.IsChecked == true,
        DispersionEnabled = DispBox.IsChecked == true, DispersionA2 = D(DispA2Box), DispersionA3 = D(DispA3Box),
        DispersionCenter = _dispCenter, DispersionHalfWidth = _dispHalf,
        LiveEnFace = LiveEfBox.IsChecked == true,
        LiveProjection = (EnFaceProjection)(LiveProjBox.SelectedIndex + 1),
        LiveDepthStart = Math.Max(I(LiveD0Box, 50), 0), LiveDepthEnd = Math.Max(I(LiveD1Box, 400), 1),
    };

    // ------------------------------------------------------------------ start / stop

    void Start_Click(object s, RoutedEventArgs e)
    {
        try
        {
            IGalvoDriver galvo; ICamera cam;
            var settings = ReadSettings();
            if (SimBox.IsChecked == true)
            {
                double[]? spec = File.Exists(settings.SpectrumPath) ? SpectrumFile.Read(settings.SpectrumPath) : null;
                galvo = new SimulatedGalvoDriver(); cam = new SimulatedCamera(spec);
            }
            else
            {
                galvo = new NiGalvoDriver(new DaqOptions { AoChannels = AoBox.Text, Counter = CtrBox.Text });
                cam = new OctoplusCamera();
            }
            _session = new OctSession(galvo, cam);
            _session.FrameReady += OnFrame;
            _session.Error += ex => Dispatcher.BeginInvoke(() => { StatusText.Text = "Error: " + ex.Message; });
            _session.SaveProgressChanged += p => Dispatcher.BeginInvoke(() =>
            {
                SaveBar.Maximum = Math.Max(p.Total, 1); SaveBar.Value = p.Saved;
                StatusText.Text = $"Saving {p.Saved}/{p.Total} (acquired {p.Acquired})";
            });
            _session.EnFaceChanged += ef => Dispatcher.BeginInvoke(() => RenderEnFace(ef));
            _session.LiveEnFaceChanged += OnLiveEnFace;
            _session.Start(settings);
            StartBtn.IsEnabled = false; StopBtn.IsEnabled = true;
            var info = _session.CameraInfo;
            CameraText.Text = info is null ? "" : $"line period {info.LinePeriodUs:F2} µs, exposure {info.ExposureTimeUs:F2} µs, {info.NumberOfBuffers} buffers";
            CalibText.Text = _session.Vendor is { } v ? "Calibration in use: VENDOR – " + v.Description
                : "Calibration in use: spectrum file – " + System.IO.Path.GetFileName(settings.SpectrumPath);
            StatusText.Text = $"Running – B-scan period {_session.Plan?.BScanPeriodMs:F2} ms, sample clock {_session.Plan?.SampleClockRate:F0} Hz"
                + (GpuReconstructor.DeviceDescription() is { } gd ? $" – GPU: {gd}" : " – no CUDA GPU (CPU processing)");
        }
        catch (Exception ex)
        {
            _session?.Dispose(); _session = null;
            StatusText.Text = "Start failed";
            MessageBox.Show(this, ex.Message, "Start failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void Stop_Click(object s, RoutedEventArgs e) => StopSession();

    void StopSession()
    {
        _session?.Dispose(); _session = null;
        StartBtn.IsEnabled = true; StopBtn.IsEnabled = false;
        StatusText.Text = "Stopped";
    }

    void Window_Closing(object? s, System.ComponentModel.CancelEventArgs e) { _saveCts?.Cancel(); StopSession(); }

    void ApplyScan_Click(object s, RoutedEventArgs e)
    {
        try { _session?.UpdateScan(ReadScan()); }
        catch (Exception ex) { StatusText.Text = "Error: " + ex.Message; }
    }

    void Exposure_LostFocus(object s, RoutedEventArgs e)
    {
        try { _session?.UpdateExposure(D(ExposureBox, 100)); }
        catch (Exception ex) { StatusText.Text = "Error: " + ex.Message; }
    }

    void Processing_Changed(object? s, RoutedEventArgs e)
    {
        if (!_ready || _session is null) return;
        var n = ReadSettings();
        _session.UpdateProcessing(c =>
        {
            c.Decibel = n.Decibel; c.Window = n.Window; c.WindowBandOnly = n.WindowBandOnly; c.ShapingEnabled = n.ShapingEnabled; c.ShapingStrength = n.ShapingStrength; c.BackgroundSubtraction = n.BackgroundSubtraction;
            c.PhaseCorrection = n.PhaseCorrection; c.CalibrationDepthLevel = n.CalibrationDepthLevel;
            c.ImageProcessing = n.ImageProcessing; c.CellHeight = n.CellHeight; c.CellWidth = n.CellWidth;
            c.IntensityMin = n.IntensityMin; c.IntensityMax = n.IntensityMax;
            c.DispersionEnabled = n.DispersionEnabled; c.DispersionA2 = n.DispersionA2; c.DispersionA3 = n.DispersionA3;
            c.DispersionCenter = n.DispersionCenter; c.DispersionHalfWidth = n.DispersionHalfWidth;
            c.UseGpu = n.UseGpu; c.LiveEnFace = n.LiveEnFace; c.LiveProjection = n.LiveProjection;
            c.LiveDepthStart = n.LiveDepthStart; c.LiveDepthEnd = n.LiveDepthEnd;
        });
    }

    void CaptureBg_Click(object s, RoutedEventArgs e) => _session?.CaptureBackground();

    // ------------------------------------------------------------------ dispersion compensation

    async void DispersionAuto_Click(object s, RoutedEventArgs e)
    {
        if (_session is null) { DispInfo.Text = "Start the system first (a mirror in the beam works best)."; return; }
        if (!GpuReconstructor.IsAvailable) { DispInfo.Text = "No usable CUDA GPU."; return; }
        DispAutoBtn.IsEnabled = false;
        DispInfo.Text = "Estimating...";
        var session = _session;
        try
        {
            int from = I(DispFromBox), to = I(DispToBox);
            bool gate = from > 0 && to > from;
            var r = await Task.Run(() => gate ? session.EstimateDispersion(minDepthBin: from, maxDepthBin: to, gated: true) : session.EstimateDispersion());
            _dispCenter = r.Parameters.Center; _dispHalf = r.Parameters.HalfWidth;
            DispA2Box.Text = r.Parameters.A2.ToString("F2", CultureInfo.InvariantCulture);
            DispA3Box.Text = r.Parameters.A3.ToString("F2", CultureInfo.InvariantCulture);
            DispBox.IsChecked = true;
            DispInfo.Text = $"a2 = {r.Parameters.A2:F1}, a3 = {r.Parameters.A3:F1} rad over k samples {r.Parameters.Center - r.Parameters.HalfWidth:F0}..{r.Parameters.Center + r.Parameters.HalfWidth:F0}; " +
                            $"sharpness x{r.SharpnessAfter / Math.Max(r.SharpnessBefore, 1e-12):F2}, peak width {r.PeakWidthBefore:F0} -> {r.PeakWidthAfter:F0} bins ({r.Evaluations} trials)";
        }
        catch (Exception ex) { DispInfo.Text = "Estimation failed: " + ex.Message; }
        finally { DispAutoBtn.IsEnabled = true; }
    }

    void DetectBand_Click(object s, RoutedEventArgs e)
    {
        var g = _session?.DetectLitBand();
        if (g is null) { ResInfo.Text = "Start the system first."; return; }
        _dispCenter = g.Value.Center; _dispHalf = g.Value.HalfWidth;
        ResInfo.Text = $"Lit band: k samples {g.Value.Center - g.Value.HalfWidth:F0}..{g.Value.Center + g.Value.HalfWidth:F0}";
        Processing_Changed(s, e);
    }

    void Shaping_Click(object s, RoutedEventArgs e)
    {
        if (_session is null) return;
        try
        {
            if (ShapeBox.IsChecked == true) _session.UpdateShaping();
            ResInfo.Text = ShapeBox.IsChecked == true ? "Shaping weights updated from the current frame." : "";
        }
        catch (Exception ex) { ResInfo.Text = ex.Message; }
        Processing_Changed(s, e);
    }

    void DispersionReset_Click(object s, RoutedEventArgs e)
    {
        DispBox.IsChecked = false; DispA2Box.Text = "0"; DispA3Box.Text = "0"; DispInfo.Text = "";
        Processing_Changed(s, e);
    }

    // ------------------------------------------------------------------ live en-face (GPU)

    void LiveEf_Changed(object? s, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (LiveEfBox.IsChecked == true)
        {
            var geo = OctSession.EnFaceGeometry(ReadScan());
            if (!GpuReconstructor.IsAvailable) LiveInfoText.Text = "No usable CUDA GPU found";
            else if (geo is null) LiveInfoText.Text = "Set MODE to 3D OCT (or 3D OCE) and press Apply scan settings";
            else LiveInfoText.Text = $"{geo.Value.rows} x {geo.Value.cols}";
            if (ImageTabs.SelectedIndex != 4) ImageTabs.SelectedIndex = 4;
        }
        Processing_Changed(s, e);
    }

    void Aspect_Changed(object s, RoutedEventArgs e) => ApplyAspect();

    /// <summary>Square pixels in the sample plane: image width : height = X amplitude : Y amplitude (3D OCT), else fill the pane.</summary>
    void ApplyAspect()
    {
        double ax = D(AmpXBox), ay = D(AmpYBox);
        bool physical = AspectBox.IsChecked == true && ax > 0 && ay > 0;
        LiveEfView.Stretch = physical ? Stretch.Uniform : Stretch.Fill;
        double ratio = physical ? ax / ay : 1;
        LiveEfHost.Width = ratio >= 1 ? 1000 : 1000 * ratio;
        LiveEfHost.Height = ratio >= 1 ? 1000 / ratio : 1000;
    }

    void OnLiveEnFace(LiveEnFaceFrame f)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (f.Rows <= 0 || f.Cols <= 0) return;
            ApplyAspect();
            float min = (float)D(IntMinBox, 20), max = (float)D(IntMaxBox, 80);
            var px = new uint[f.Rows * f.Cols];
            float scale = max > min ? 255f / (max - min) : 0;
            for (int i = 0; i < px.Length; i++) px[i] = _palette[(int)Math.Clamp((f.Data[i] - min) * scale, 0, 255)];
            var bmp = BitmapSource.Create(f.Cols, f.Rows, 96, 96, PixelFormats.Bgr32, null, px, f.Cols * 4);
            bmp.Freeze();
            LiveEfImage.Source = bmp;
            LiveEfMarker.Children.Clear();
            if (LiveEfImage.ActualHeight > 0)
            {
                double y = (f.CurrentRow + 1.0) / f.Rows * LiveEfImage.ActualHeight;
                LiveEfMarker.Children.Add(new Line { X1 = 0, X2 = LiveEfImage.ActualWidth, Y1 = y, Y2 = y, Stroke = Brushes.Red, StrokeThickness = 1 });
            }
            LiveInfoText.Text = $"{f.Rows} x {f.Cols}, volume {f.Volume}, GPU {f.GpuMsPerFrame:F2} ms/B-scan, {f.Processed} B-scans, {f.Dropped} dropped";
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    void Palette_Changed(object s, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        _palette = PaletteBox.SelectedIndex switch
        {
            1 => Palettes.Speckle(PaletteScale.Linear),
            2 => Palettes.Speckle(PaletteScale.Quadratic),
            3 => Palettes.Speckle(PaletteScale.Logarithmic),
            _ => Palettes.Grey(),
        };
        if (_last is not null) Render(_last);
    }

    void BrowseVendor_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog
        {
            Title = "Vendor spectrometer calibration",
            Filter = "Vendor calibration (*.txt;*.docx)|*.txt;*.docx|All files|*.*",
        };
        if (d.ShowDialog(this) != true) return;
        try
        {
            var vc = VendorCalibration.Load(d.FileName);
            VendorBox.Text = d.FileName;
            VendorInfo.Text = (vc.Kind == VendorCalibrationKind.PixelMap ? "Pixel map: " : "Wavelength polynomial: ") + vc.Description +
                              " - replaces the spectrum file" +
                              (vc.Kind == VendorCalibrationKind.PixelMap ? "; Doppler/variance/contrast use the CPU path." : ".");
            if (_session is not null) StatusText.Text = "Stop and Start again to apply the vendor calibration";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Vendor calibration", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void ClearVendor_Click(object s, RoutedEventArgs e)
    {
        VendorBox.Text = ""; VendorInfo.Text = "";
        if (_session is not null) StatusText.Text = "Stop and Start again to use the spectrum file";
    }

    void BrowseSpectrum_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Spectrum (*.spectrum)|*.spectrum|All files|*.*" };
        if (d.ShowDialog(this) == true) SpectrumBox.Text = d.FileName;
    }

    void BrowseSave_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog(this) == true) SaveDirBox.Text = d.FolderName;
    }

    // ------------------------------------------------------------------ save

    async void Save_Click(object s, RoutedEventArgs e) => await RunSave(dummy: false);
    async void DummySave_Click(object s, RoutedEventArgs e) => await RunSave(dummy: true);
    void CancelSave_Click(object s, RoutedEventArgs e) => _saveCts?.Cancel();

    async Task RunSave(bool dummy)
    {
        if (_session is null) { StatusText.Text = "Start the system first"; return; }
        if (_saveCts is not null) return;
        _saveCts = new CancellationTokenSource();
        var token = _saveCts.Token;
        var opt = new SaveOptions
        {
            Directory = SaveDirBox.Text, Dummy = dummy,
            EnFaceDepthStart = I(EfStartBox, 50), EnFaceDepthEnd = I(EfEndBox, 400),
            OceCursorA = I(Cur1Box, 100), OceCursorB = I(Cur2Box, 300),
            OceDepthStart = I(OceDStartBox, 50), OceDepthLength = I(OceDLenBox, 400),
        };
        var session = _session;
        try
        {
            StatusText.Text = "Saving…";
            var p = await Task.Run(() => session.Save(opt, token));
            StatusText.Text = $"Saved {p.Saved}/{p.Total} B-scans" + (dummy ? " (dummy)" : $" to {opt.Directory}");
        }
        catch (Exception ex)
        {
            StatusText.Text = "Save failed";
            MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _saveCts?.Dispose(); _saveCts = null; SaveBar.Value = 0; }
    }

    // ------------------------------------------------------------------ display

    void OnFrame(FrameResult f)
    {
        _last = f;
        Dispatcher.BeginInvoke(() =>
        {
            Render(f);
            _fpsCount++;
            if (_fpsClock.ElapsedMilliseconds >= 1000)
            {
                FpsText.Text = $"{_fpsCount * 1000.0 / _fpsClock.ElapsedMilliseconds:F1} B-scans/s, queue {f.QueueLength}";
                _fpsCount = 0; _fpsClock.Restart();
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    void ImageTabs_Changed(object s, SelectionChangedEventArgs e) { if (_last is not null && e.Source == ImageTabs) Render(_last); }
    void Canvas_SizeChanged(object s, SizeChangedEventArgs e) { if (_last is not null) RenderPlots(_last); }

    void Render(FrameResult f)
    {
        if (!f.EngineOk) return;
        switch (ImageTabs.SelectedIndex)
        {
            case 0: IntensityImage.Source = MakeImage(f.Intensity, f.Alines, f.Depth, (float)D(IntMinBox, 20), (float)D(IntMaxBox, 80), _palette); break;
            case 1: PhaseImage.Source = MakeImage(f.Phase, f.Alines, f.Depth, -MathF.PI, MathF.PI, _phasePalette); break;
            case 2: PhaseDiffImage.Source = MakeImage(PhaseDifference(f), f.Alines, f.Depth, -MathF.PI, MathF.PI, _phasePalette); break;
            case 4: case 5: break;
            case 3: if (f.Image.Length > 0) ProcImage.Source = MakeImage(f.Image, f.ImageRows, f.ImageCols, MathF.Min(-MathF.PI, 0), MathF.PI, _phasePalette); break;
        }
        RenderPlots(f);
    }

    /// <summary>Phase difference of neighbouring A-lines: arg(conj(z[j]) * z[j+1]).</summary>
    static float[] PhaseDifference(FrameResult f)
    {
        var r = new float[f.Alines * f.Depth];
        if (f.Re.Length != r.Length) return r;
        for (int j = 0; j < f.Alines - 1; j++)
            for (int d = 0; d < f.Depth; d++)
            {
                int a = j * f.Depth + d, b = a + f.Depth;
                double re = f.Re[a] * f.Re[b] + f.Im[a] * f.Im[b];
                double im = f.Re[a] * f.Im[b] - f.Im[a] * f.Re[b];
                r[a] = (float)Math.Atan2(im, re);
            }
        return r;
    }

    /// <summary>Row-major [A-line][depth] data shown with A-line on the horizontal and depth on the vertical axis.</summary>
    static BitmapSource MakeImage(float[] data, int alines, int depth, float min, float max, uint[] palette)
    {
        if (alines <= 0 || depth <= 0 || data.Length < alines * depth) return new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgr32, null);
        var px = new uint[alines * depth];
        float scale = max > min ? 255f / (max - min) : 0;
        for (int a = 0; a < alines; a++)
            for (int d = 0; d < depth; d++)
            {
                int idx = (int)Math.Clamp((data[a * depth + d] - min) * scale, 0, 255);
                px[d * alines + a] = palette[idx];
            }
        var bmp = BitmapSource.Create(alines, depth, 96, 96, PixelFormats.Bgr32, null, px, alines * 4);
        bmp.Freeze();
        return bmp;
    }

    // cursor of the intensity graph: X = A-line, Y = depth
    void Image_MouseDown(object s, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_last is null || !_last.EngineOk || IntensityImage.ActualWidth < 1) return;
        var pt = e.GetPosition(IntensityImage);
        _curX = Math.Clamp((int)(pt.X / IntensityImage.ActualWidth * _last.Alines), 0, _last.Alines - 1);
        _curY = Math.Clamp((int)(pt.Y / IntensityImage.ActualHeight * _last.Depth), 0, _last.Depth - 1);
        AlineBox.Text = _curX.ToString(CultureInfo.InvariantCulture);
        Render(_last);
    }

    void PlotTabs_Changed(object s, SelectionChangedEventArgs e) { if (_last is not null && e.Source is TabControl) RenderPlots(_last); }

    void DrawCursor(FrameResult f)
    {
        CursorLayer.Children.Clear();
        if (_curX < 0 || IntensityImage.ActualWidth < 1) return;
        double x = (_curX + 0.5) / f.Alines * IntensityImage.ActualWidth, y = (_curY + 0.5) / f.Depth * IntensityImage.ActualHeight;
        CursorLayer.Children.Add(new Line { X1 = x, X2 = x, Y1 = 0, Y2 = IntensityImage.ActualHeight, Stroke = Brushes.Yellow, StrokeThickness = 1 });
        CursorLayer.Children.Add(new Line { X1 = 0, X2 = IntensityImage.ActualWidth, Y1 = y, Y2 = y, Stroke = Brushes.Yellow, StrokeThickness = 1 });
        CursorText.Text = $"Cursor: A-line {_curX}, depth {_curY}";
    }

    static double[] Column(float[] data, int alines, int depth, int col)
    {
        var r = new double[alines];
        for (int j = 0; j < alines; j++) r[j] = data[j * depth + col];
        return r;
    }

    static double[] Row<T>(T[] data, int row, int len, Func<T, double> conv)
    {
        var r = new double[len];
        for (int d = 0; d < len; d++) r[d] = conv(data[row * len + d]);
        return r;
    }

    void RenderPlots(FrameResult f)
    {
        if (!f.EngineOk || f.Alines == 0) return;
        DrawCursor(f);
        int aline = Math.Clamp(I(AlineBox, 0), 0, f.Alines - 1);
        int depth2 = Math.Clamp(I(DepthBox, 0), 0, f.Depth - 1);
        int cursorDepth = _curY >= 0 ? Math.Clamp(_curY, 0, f.Depth - 1) : depth2;
        int cursorX = _curX >= 0 ? Math.Clamp(_curX, 0, f.Alines - 1) : aline;

        // Structural tabs
        switch (StructTabs.SelectedIndex)
        {
            case 0: Plot(AscanCanvas, Row(f.Intensity, aline, f.Depth, v => v), Brushes.LimeGreen); break;
            case 1:
                if (f.Raw.Length >= (aline + 1) * 2048 && f.Raw.Length % f.Alines == 0)
                {
                    int w = f.Raw.Length / f.Alines;
                    Plot(RawCanvas, Row(f.Raw, aline, w, v => v), Brushes.DeepSkyBlue);
                }
                break;
            case 2: Plot(ProfileCanvas, Column(f.Intensity, f.Alines, f.Depth, cursorDepth), Brushes.Gold); break;
        }

        // Phase tabs: profile 1 = phase at the cursor depth, profile 2 = phase at "depth level 2"
        var prof1 = Column(f.Phase, f.Alines, f.Depth, cursorDepth);
        var prof2 = Column(f.Phase, f.Alines, f.Depth, depth2);
        bool sub = PhaseSubBox.IsChecked == true;
        bool unwrap = UnwrapBox.IsChecked == true;
        switch (PhaseTabs.SelectedIndex)
        {
            case 0:
            {
                var p = new double[prof1.Length];
                for (int j = 0; j < p.Length; j++) p[j] = sub ? prof1[j] - prof2[j] : prof1[j];
                StdText.Text = $"Std. dev.: {PhaseTools.StdDev(p):F4}";
                if (unwrap) p = PhaseTools.Unwrap(p);
                int z = Math.Clamp(I(ZeroBox, 0), 0, p.Length - 1);
                double zero = p[z];
                for (int j = 0; j < p.Length; j++) p[j] -= zero;
                Plot(PhaseCanvas, p, Brushes.Orange);
                break;
            }
            case 1:
            {
                var u = PhaseTools.Unwrap(prof1);
                StdText.Text = $"Std. dev.: {PhaseTools.StdDev(u):F4}";
                var d = new double[Math.Max(u.Length - 1, 0)];
                for (int j = 0; j < d.Length; j++) d[j] = u[j + 1] - u[j];
                Plot(PhaseDiffCanvas, d, Brushes.OrangeRed);
                break;
            }
            case 2:
                if (PhaseTools.PhaseProfileFft(prof1, prof2, sub, I(FftOffBox, 2), out var fft))
                    Plot(PhaseFftCanvas, fft, Brushes.Violet);
                break;
            case 3:
                Plot(PhaseAscanCanvas, Row(f.Phase, cursorX, f.Depth, v => v), Brushes.Cyan);
                break;
        }
    }

    void RenderEnFace(EnFaceData ef)
    {
        if (ef.Rows <= 0 || ef.Cols <= 0) return;
        var px = new uint[ef.Rows * ef.Cols];
        var grey = Palettes.Grey();
        for (int i = 0; i < px.Length; i++) px[i] = grey[ef.Intensity[i]];
        var bmp = BitmapSource.Create(ef.Cols, ef.Rows, 96, 96, PixelFormats.Bgr32, null, px, ef.Cols * 4);
        bmp.Freeze();
        EnFaceImage.Source = bmp;
        if (ef.Phase is { } ph)
        {
            double min = ph.Min(), max = ph.Max();
            if (max <= min) max = min + 1;
            var pp = new uint[ph.Length];
            for (int i = 0; i < ph.Length; i++) pp[i] = _phasePalette[(int)Math.Clamp((ph[i] - min) / (max - min) * 255, 0, 255)];
            var pb = BitmapSource.Create(ef.Cols, ef.Rows, 96, 96, PixelFormats.Bgr32, null, pp, ef.Cols * 4);
            pb.Freeze();
            EnFacePhaseImage.Source = pb;
        }
        if (ImageTabs.SelectedIndex != 5) ImageTabs.SelectedIndex = 5;
    }

    static void Plot(Canvas c, double[] y, Brush stroke)
    {
        c.Children.Clear();
        if (y.Length < 2 || c.ActualWidth < 2 || c.ActualHeight < 2) return;
        double min = double.MaxValue, max = double.MinValue;
        foreach (var v in y) { if (double.IsFinite(v)) { if (v < min) min = v; if (v > max) max = v; } }
        if (min >= max) { max = min + 1; }
        var pl = new Polyline { Stroke = stroke, StrokeThickness = 1 };
        for (int i = 0; i < y.Length; i++)
        {
            double x = i * (c.ActualWidth - 1) / (y.Length - 1);
            double yy = c.ActualHeight - 1 - (y[i] - min) / (max - min) * (c.ActualHeight - 2);
            pl.Points.Add(new Point(x, double.IsFinite(yy) ? yy : c.ActualHeight));
        }
        c.Children.Add(pl);
        var lbl = new TextBlock { Text = $"{min:F2} … {max:F2}", Foreground = Brushes.Gray, FontSize = 10 };
        c.Children.Add(lbl);
    }
}
