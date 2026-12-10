using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using SdOct.Core.Hardware;
using SdOct.Core.Oct;
using SdOct.Core.Spectrum;
using SdOct.UI;

namespace SdOct.SpectrumAnalyzer;

/// <summary>
/// Port of Spectrum_Analyzer_U8[OctoPlus].vi: derives the pixel -> wavelength table of the spectrometer from the fringe of a
/// mirror (Hilbert phase method), fits it with a polynomial and writes ".spectrum" files used by the OCT program.
/// </summary>
public partial class MainWindow : Window
{
    SpectrumFrameSource? _source;
    readonly object _lock = new();
    byte[]? _frame;
    SpectrumResult? _result, _fixed;
    SpectrumSettings _settings = new();
    bool _ready;

    public MainWindow()
    {
        InitializeComponent();
        FinalPlot.CursorsEnabled = true;
        FinalPlot.CursorsChanged += () =>
        {
            _settings.CursorA = FinalPlot.CursorA is { } a ? (int)a : null;
            _settings.CursorB = FinalPlot.CursorB is { } b ? (int)b : null;
            Reanalyze();
        };
        _ready = true;
        if (Environment.GetCommandLineArgs().Contains("--hw-mirror"))
            Loaded += async (_, _) =>
            {
                SimBox.IsChecked = false; StartWlBox.Text = "625"; EndWlBox.Text = "775"; SpeedBox.Text = "10000"; ExposureBox.Text = "99"; OrderBox.Text = "2";
                Start_Click(this, new RoutedEventArgs());
                await Task.Delay(2500);
                AutoRange_Click(this, new RoutedEventArgs());
            };
        if (Environment.GetCommandLineArgs().Contains("--simulate"))
            Loaded += (_, _) => { SimBox.IsChecked = true; Start_Click(this, new RoutedEventArgs()); };
    }

    static double D(System.Windows.Controls.TextBox b, double f) =>
        double.TryParse(b.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : f;

    void ReadSettings()
    {
        _settings.StartWavelengthNm = D(StartWlBox, 720);
        _settings.EndWavelengthNm = D(EndWlBox, 890);
        _settings.StartIndex = (int)D(StartIdxBox, 0);
        _settings.EndIndex = (int)D(EndIdxBox, 0);
        _settings.PinEndsToRange = PinBox.IsChecked == true;
        _settings.PolynomialOrder = (int)D(OrderBox, 3);
        _settings.PeakThreshold = (int)D(ThreshBox, 0);
        _settings.RowIndex1 = (int)D(Row1Box, 0);
        _settings.RowIndex2 = (int)D(Row2Box, 0);
    }

    // ------------------------------------------------------------------ run control

    void Start_Click(object s, RoutedEventArgs e)
    {
        try
        {
            ReadSettings();
            IGalvoDriver galvo; ICamera cam;
            if (SimBox.IsChecked == true) { galvo = new SimulatedGalvoDriver(); cam = new MirrorSimulatedCamera(_settings); }
            else { galvo = new NiGalvoDriver(new DaqOptions { AoChannels = AoBox.Text, Counter = CtrBox.Text }); cam = new OctoplusCamera(); }
            _source = new SpectrumFrameSource(galvo, cam);
            _source.FrameReady += OnFrame;
            _source.Error += ex => Dispatcher.BeginInvoke(() => StatusText.Text = "Error: " + ex.Message);
            _source.Start((uint)Math.Max((int)D(SpeedBox, 50000), 1), D(ExposureBox, 20), (uint)Math.Max((int)D(WidthBox, 1000), 2), IfaceBox.Text);
            var c = _source.CameraInfo!;
            InfoText.Text = $"RAW A-line size {_source.RawAlineSize}, line period {c.LinePeriodUs:F2} µs, exposure {c.ExposureTimeUs:F2} µs";
            StatusText.Text = "Running";
            StartBtn.IsEnabled = false; StopBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            _source?.Dispose(); _source = null;
            MessageBox.Show(this, ex.Message, "Start failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void Stop_Click(object s, RoutedEventArgs e) => StopSource();

    void StopSource()
    {
        _source?.Dispose(); _source = null;
        StartBtn.IsEnabled = true; StopBtn.IsEnabled = false; StatusText.Text = "Stopped (last result kept)";
    }

    void Window_Closing(object? s, System.ComponentModel.CancelEventArgs e) => StopSource();

    void AutoRange_Click(object s, RoutedEventArgs e)
    {
        byte[]? f; int alines, n;
        lock (_lock) { f = _frame; alines = _result?.Alines ?? 0; n = _result?.RawSize ?? 0; }
        if (f is null) { StatusText.Text = "Start the acquisition first"; return; }
        var (lo, hi) = SpectrumCalibrator.DetectIlluminatedRange(f, alines, n);
        StartIdxBox.Text = lo.ToString(CultureInfo.InvariantCulture);
        EndIdxBox.Text = hi.ToString(CultureInfo.InvariantCulture);
        FinalPlot.SetCursors(null, null);
        _settings.CursorA = _settings.CursorB = null;
        StatusText.Text = $"Lit pixel range {lo} … {hi} ({hi - lo} pixels); start/end wavelength now refer to these pixels";
        ReadSettings();
        Reanalyze();
    }

    void Fix_Click(object s, RoutedEventArgs e)
    {
        lock (_lock) _fixed = FixBox.IsChecked == true ? _result : null;
    }

    void Param_Changed(object s, RoutedEventArgs e)
    {
        if (!_ready) return;
        ReadSettings();
        Reanalyze();
    }

    // ------------------------------------------------------------------ analysis

    void OnFrame(byte[] frame)
    {
        var src = _source;
        if (src is null) return;
        Analyze(frame, src.Alines, src.RawAlineSize);
    }

    void Reanalyze()
    {
        byte[]? f; int alines = 0, n = 0;
        lock (_lock) { f = _frame; if (_result is not null) { alines = _result.Alines; n = _result.RawSize; } }
        if (f is null) return;
        Task.Run(() => Analyze(f, alines, n));
    }

    void Analyze(byte[] frame, int alines, int n)
    {
        SpectrumSettings s; SpectrumResult? fix;
        lock (_lock) { s = Snapshot(_settings); fix = _fixed; }
        try
        {
            var r = SpectrumCalibrator.Analyze(frame, alines, n, s, fix);
            lock (_lock) { _frame = frame; _result = r; }
            Dispatcher.BeginInvoke(() => Render(frame, r), System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex) { Dispatcher.BeginInvoke(() => StatusText.Text = "Analysis error: " + ex.Message); }
    }

    static SpectrumSettings Snapshot(SpectrumSettings s) => new()
    {
        StartWavelengthNm = s.StartWavelengthNm, EndWavelengthNm = s.EndWavelengthNm, StartIndex = s.StartIndex,
        PolynomialOrder = s.PolynomialOrder, EndIndex = s.EndIndex, PinEndsToRange = s.PinEndsToRange, CursorA = s.CursorA, CursorB = s.CursorB, DcBins = s.DcBins,
        PeakThreshold = s.PeakThreshold, RowIndex1 = s.RowIndex1, RowIndex2 = s.RowIndex2,
    };

    void View_Changed(object s, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        byte[]? f; SpectrumResult? r;
        lock (_lock) { f = _frame; r = _result; }
        if (f is not null && r is not null) Render(f, r);
    }

    // ------------------------------------------------------------------ display

    static PlotSeries Ser(string name, Color c, double[] y, double[]? x = null) => new() { Name = name, Color = c, Y = y, X = x };

    static double[] Row(byte[] frame, int row, int n)
    {
        var r = new double[n];
        for (int i = 0; i < n; i++) r[i] = frame[row * n + i];
        return r;
    }

    static double[] Indices(int start, int count)
    {
        var x = new double[count];
        for (int i = 0; i < count; i++) x[i] = start + i;
        return x;
    }

    void Render(byte[] frame, SpectrumResult r)
    {
        int n = r.RawSize, h = r.Alines;
        int r1 = Math.Clamp(_settings.RowIndex1, 0, h - 1), r2 = Math.Clamp(_settings.RowIndex2, 0, h - 1);
        var row1 = frame.AsSpan(r1 * n, n).ToArray();

        FitText.Text = $"Fit region: pixels {r.FitStart} … {r.FitEnd} (order {_settings.PolynomialOrder})";
        SdText.Text = $"Phases SD (mean): {r.PhaseSd.Average():F4} rad";
        PeakText.Text = $"Peaks: {r.PeakCount}, std. dev. after peak selection: {r.PeakPhaseStdDev:F4} rad";
        CoefText.Text = (r.ModelCoefficients is { } mc
            ? "Pinned model  lambda = linear + u(1-u)(c1 + c2 u ..), u = 0..1 over pixels " + $"{r.StartIndex}-{r.EndIndex}\n" +
              string.Join("\n", mc.Select((c, i) => $"c{i + 1} = {c:F2} nm  (A-line spread {r.ModelCoefficientSpread![i]:F2})"))
            : "") + "\nPolynomial coefficients (power of pixel index):\n" +
            string.Join("\n", r.PolynomialCoefficients.Select((c, i) => $"c{i} = {c:E6}"));
        if (_source is not null) StatusText.Text = $"Running – frame {_source.Acquired}";

        // ---- RAW spectrums
        switch (RawBox.SelectedIndex)
        {
            case 0:
                RawPlot.SetSeries(Ser($"row {r1}", Colors.LimeGreen, Row(frame, r1, n)), Ser($"row {r2}", Colors.DeepSkyBlue, Row(frame, r2, n)));
                break;
            case 1:
            {
                var one = row1;
                var lk = (double[] spec) => OctOps.LinearKFringeU8(one, 1, n, spec);
                RawPlot.SetSeries(Ser("raw", Colors.Gray, Row(frame, r1, n)),
                    Ser("lin-k (spectrum)", Colors.LimeGreen, lk(r.RegularFull)),
                    Ser("lin-k (stepwise)", Colors.Orange, lk(r.StepWise)),
                    Ser("lin-k (full fit)", Colors.DeepSkyBlue, lk(r.FullFitted)));
                break;
            }
            case 2:
            {
                var re = r.AveragedAnalytic.Select(c => c.Real).ToArray();
                RawPlot.SetSeries(Ser("averaged raw", Colors.LimeGreen, r.AveragedRaw), Ser("Hilbert (Re)", Colors.Orange, re));
                break;
            }
            case 3:
            {
                var p1 = r.Phases1 ?? Array.Empty<double>();
                RawPlot.SetSeries(Ser("averaged", Colors.LimeGreen, r.UnwrappedPhase, Indices(r.StartIndex, r.UnwrappedPhase.Length)),
                                  Ser($"row {r1}", Colors.Orange, p1, Indices(r.StartIndex, p1.Length)));
                break;
            }
            default:
                RawPlot.SetSeries(Ser("phase at peaks", Colors.LimeGreen, r.PeakPhases), Ser("best line", Colors.Orange, r.PeakPhaseFit));
                break;
        }

        // ---- final spectrums
        var xs = Indices(r.StartIndex, r.Spectrum.Length);
        var xn = Indices(0, r.StepWise.Length);
        var xf = Indices(0, r.FullFitted.Length);
        if (FinalBox.SelectedIndex == 0)
            FinalPlot.SetSeries(Ser("spectrum", Colors.Gray, r.Spectrum, xs), Ser("stepwise", Colors.Orange, r.StepWise, xn),
                Ser("full fit", Colors.DeepSkyBlue, r.FullFitted[r.StartIndex..r.EndIndex], xs));
        else
        {
            double[] K(double[] l) => l.Select(v => 2 * Math.PI / v * 1000).ToArray();   // rad/µm
            FinalPlot.SetSeries(Ser("spectrum", Colors.Gray, K(r.Spectrum), xs), Ser("stepwise", Colors.Orange, K(r.StepWise), xn),
                Ser("full fit", Colors.DeepSkyBlue, K(r.FullFitted[r.StartIndex..r.EndIndex]), xs));
        }
        FinalPlot.SetCursors(_settings.CursorA ?? FinalPlot.CursorA, _settings.CursorB ?? FinalPlot.CursorB);

        // ---- FFT
        switch (FftBox.SelectedIndex)
        {
            case 0: FftPlot.SetSeries(Ser("FFT, spectrum", Colors.LimeGreen, OctOps.SimpleLinFftU8(row1, 1, n, r.StepWise, true, true))); break;
            case 1: FftPlot.SetSeries(Ser("FFT, stepwise spectrum", Colors.Orange, OctOps.SimpleLinFftU8(row1, 1, n, r.StepWise, true, true))); break;
            case 2: FftPlot.SetSeries(Ser("FFT, full fit", Colors.DeepSkyBlue, OctOps.SimpleLinFftU8(row1, 1, n, r.FullFitted, true, true))); break;
            case 3: FftPlot.SetSeries(Ser("FFT, no interpolation", Colors.Gray, SpectrumCalibrator.PlainFft(frame, r1, n))); break;
            default: FftPlot.SetSeries(Ser("phases SD per A-line", Colors.Violet, r.PhaseSd)); break;
        }
    }

    // ------------------------------------------------------------------ save

    void SaveRegular_Click(object s, RoutedEventArgs e) => Save(_result?.RegularFull, "regular");
    void SaveStep_Click(object s, RoutedEventArgs e) => Save(StrictlyIncreasing(_result?.StepWise), "stepwise");

    /// <summary>The stepwise spectrum has constant plateaus outside the fitted range; give them a negligible slope so every wavelength is unique.</summary>
    static double[]? StrictlyIncreasing(double[]? a)
    {
        if (a is null) return null;
        var r = (double[])a.Clone();
        for (int i = 1; i < r.Length; i++) if (r[i] <= r[i - 1]) r[i] = r[i - 1] + 1e-6;
        return r;
    }
    void SaveFull_Click(object s, RoutedEventArgs e) => Save(_result?.FullFitted, "full_fit");

    void Save(double[]? spectrum, string kind)
    {
        if (spectrum is null) { StatusText.Text = "Nothing to save yet – start the acquisition first"; return; }
        var d = new SaveFileDialog { Filter = "FD-OCT spectrum file (*.spectrum)|*.spectrum", FileName = $"{kind}.spectrum", Title = "Choose the spectrum file" };
        if (d.ShowDialog(this) != true) return;
        WriteSpectrum(d.FileName, spectrum);
        StatusText.Text = $"Saved {spectrum.Length} wavelengths to {d.FileName}";
    }

    /// <summary>Sorted ascending, "%.6f", one value per line, CRLF (same layout as the .spectrum files of the OCT program).</summary>
    public static void WriteSpectrum(string path, double[] spectrum)
    {
        var sorted = (double[])spectrum.Clone();
        Array.Sort(sorted);
        var sb = new StringBuilder();
        foreach (var v in sorted) sb.Append(v.ToString("F6", CultureInfo.InvariantCulture)).Append("\r\n");
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
    }
}

/// <summary>Synthetic mirror fringe whose spectrometer matches <see cref="SpectrumSettings"/> (nonlinear in pixel).</summary>
sealed class MirrorSimulatedCamera : ICamera
{
    readonly SpectrumSettings _s;
    CameraConfig _cfg = new();
    DateTime _next;
    readonly Random _rnd = new(7);
    public MirrorSimulatedCamera(SpectrumSettings s) => _s = s;
    public CameraInfo Start(CameraConfig c) { _cfg = c; _next = DateTime.UtcNow; return new CameraInfo { RawAlineSize = c.RawAlineSize, LinePeriodUs = 1e6 / c.CameraSpeedHz, ExposureTimeUs = c.ExposureTimeUs, NumberOfBuffers = c.NumberOfBuffers }; }
    public long ExtractFrame(long b, byte[] frame, int t)
    {
        var wait = _next - DateTime.UtcNow; if (wait > TimeSpan.Zero) Thread.Sleep(wait);
        _next = DateTime.UtcNow.AddMilliseconds(100);
        int n = _cfg.RawAlineSize, h = (int)_cfg.BScanWidth;
        double l0 = _s.StartWavelengthNm, l1 = _s.EndWavelengthNm;
        for (int y = 0; y < h; y++)
            for (int i = 0; i < n; i++)
            {
                double u = i / (double)(n - 1);
                double lambda = l0 + (l1 - l0) * (u + 0.03 * Math.Sin(Math.PI * u));
                frame[y * n + i] = (byte)Math.Clamp(128 + 90 * Math.Cos(2 * (2 * Math.PI / (lambda / 1000.0)) * 226) + _rnd.Next(-2, 3), 0, 255);
            }
        return b;
    }
    public void Stop() { }
    public void Dispose() { }
}
