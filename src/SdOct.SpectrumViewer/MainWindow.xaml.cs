using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SdOct.Core.Hardware;
using SdOct.Core.Spectrum;
using SdOct.UI;

namespace SdOct.SpectrumViewer;

/// <summary>Port of Spectrum_Viewer_U8[OctoPlus].vi: live raw fringe (spectrum) of two selectable A-lines.</summary>
public partial class MainWindow : Window
{
    SpectrumFrameSource? _source;
    int _row1, _row2;
    long _shown;
    DateTime _t0;

    public MainWindow()
    {
        InitializeComponent();
        // "--simulate": start immediately with simulated hardware (used for smoke tests / demos)
        if (Environment.GetCommandLineArgs().Contains("--simulate"))
            Loaded += (_, _) => { SimBox.IsChecked = true; Start_Click(this, new RoutedEventArgs()); };
    }

    static int I(System.Windows.Controls.TextBox b, int fallback) =>
        int.TryParse(b.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    void Start_Click(object s, RoutedEventArgs e)
    {
        try
        {
            IGalvoDriver galvo; ICamera cam;
            if (SimBox.IsChecked == true) { galvo = new SimulatedGalvoDriver(); cam = new SimulatedCamera(); }
            else { galvo = new NiGalvoDriver(new DaqOptions { AoChannels = AoBox.Text, Counter = CtrBox.Text }); cam = new OctoplusCamera(); }
            _source = new SpectrumFrameSource(galvo, cam);
            _source.FrameReady += OnFrame;
            _source.Error += ex => Dispatcher.BeginInvoke(() => StatusText.Text = "Error: " + ex.Message);
            _source.Start((uint)Math.Max(I(SpeedBox, 20000), 1), double.Parse(ExposureBox.Text, CultureInfo.InvariantCulture),
                (uint)Math.Max(I(WidthBox, 1000), 2), IfaceBox.Text);
            var c = _source.CameraInfo!;
            InfoText.Text = $"RAW A-line size {_source.RawAlineSize}, line period {c.LinePeriodUs:F2} µs, exposure {c.ExposureTimeUs:F2} µs";
            StatusText.Text = "Running";
            StartBtn.IsEnabled = false; StopBtn.IsEnabled = true;
            _shown = 0; _t0 = DateTime.UtcNow;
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
        StartBtn.IsEnabled = true; StopBtn.IsEnabled = false; StatusText.Text = "Stopped";
    }

    void Window_Closing(object? s, System.ComponentModel.CancelEventArgs e) => StopSource();

    void OnFrame(byte[] frame)
    {
        var src = _source;
        if (src is null) return;
        int n = src.RawAlineSize, h = src.Alines;
        int r1 = Math.Clamp(_row1, 0, h - 1), r2 = Math.Clamp(_row2, 0, h - 1);
        var a = new double[n]; var b = new double[n];
        for (int i = 0; i < n; i++) { a[i] = frame[r1 * n + i]; b[i] = frame[r2 * n + i]; }
        Dispatcher.BeginInvoke(() =>
        {
            _row1 = I(Row1Box, 0); _row2 = I(Row2Box, 0);
            Plot.SetSeries(new PlotSeries { Name = $"row {r1}", Color = Colors.LimeGreen, Y = a },
                           new PlotSeries { Name = $"row {r2}", Color = Colors.DeepSkyBlue, Y = b });
            _shown++;
            StatusText.Text = $"Running – {_shown / Math.Max((DateTime.UtcNow - _t0).TotalSeconds, 0.001):F1} frames/s shown";
        }, System.Windows.Threading.DispatcherPriority.Background);
    }
}
