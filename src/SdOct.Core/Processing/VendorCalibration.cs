using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace SdOct.Core.Processing;

public enum VendorCalibrationKind
{
    /// <summary>One fractional pixel position per k-linear output sample (e.g. WPOCT "calibration_C-00403_111317.txt").</summary>
    PixelMap,
    /// <summary>Wavelength polynomial lambda(nm) = C0 + C1 p + C2 p^2 + C3 p^3 (e.g. the "Calibration Report" of a Wasatch spectrometer).</summary>
    WavelengthPolynomial,
}

/// <summary>A spectrometer calibration supplied by the vendor, in one of the two usual forms.</summary>
public sealed class VendorCalibration
{
    public VendorCalibrationKind Kind { get; init; }
    public string SourcePath { get; init; } = "";
    /// <summary>Description for the UI (serial number, range, ...).</summary>
    public string Description { get; init; } = "";
    /// <summary>PixelMap: fractional pixel position of each of the n k-linear samples.</summary>
    public double[] PixelMap { get; init; } = Array.Empty<double>();
    /// <summary>WavelengthPolynomial: C0..C3.</summary>
    public double[] Coefficients { get; init; } = Array.Empty<double>();
    public string? SerialNumber { get; init; }

    /// <summary>Wavelength (nm) of every pixel of an n-pixel line from the polynomial (first pixel index 0).</summary>
    public double[] WavelengthPerPixel(int n)
    {
        if (Kind != VendorCalibrationKind.WavelengthPolynomial) throw new InvalidOperationException("not a wavelength polynomial");
        var w = new double[n];
        for (int i = 0; i < n; i++)
        {
            double p = i;
            w[i] = Coefficients[0] + Coefficients[1] * p + Coefficients[2] * p * p + Coefficients[3] * p * p * p;
        }
        return w;
    }

    /// <summary>
    /// Pixel positions of n equally spaced wavenumbers between the wavelengths of the first and last pixel - the same kind of table as a
    /// vendor pixel map, derived from the polynomial (used to compare the two files).
    /// </summary>
    public static double[] PixelMapFromWavelengths(double[] wavelengthPerPixel)
    {
        int n = wavelengthPerPixel.Length;
        var map = new double[n];
        double k0 = 1 / wavelengthPerPixel[0], k1 = 1 / wavelengthPerPixel[^1];
        int p = 0;
        for (int j = 0; j < n; j++)
        {
            double k = k0 + (k1 - k0) * j / (n - 1);
            double lam = 1 / k;
            while (p < n - 2 && wavelengthPerPixel[p + 1] < lam) p++;
            double a = wavelengthPerPixel[p], b = wavelengthPerPixel[p + 1];
            map[j] = p + (b != a ? (lam - a) / (b - a) : 0);
        }
        return map;
    }

    /// <summary>Loads a ".txt" (pixel map or coefficient list) or a ".docx" calibration report.</summary>
    public static VendorCalibration Load(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string text = ext == ".docx" ? DocxText(path) : File.ReadAllText(path);

        var coeffs = ParseCoefficients(text);
        if (coeffs is not null)
        {
            string? serial = Regex.Match(text, @"Serial Number\s*-\s*([A-Za-z0-9\-]+)").Groups[1].Value;
            if (serial.Length == 0) serial = null;
            var range = Regex.Match(text, @"Wavelength Range\s*([0-9.]+)\s*-\s*([0-9.]+)\s*nm");
            string desc = $"wavelength polynomial C0..C3" + (serial is null ? "" : $", unit {serial}") +
                          (range.Success ? $", range {range.Groups[1].Value}-{range.Groups[2].Value} nm" : "");
            return new VendorCalibration { Kind = VendorCalibrationKind.WavelengthPolynomial, SourcePath = path, Coefficients = coeffs, Description = desc, SerialNumber = serial };
        }

        var nums = new List<double>();
        foreach (var line in text.Split('\n', '\r'))
        {
            var t = line.Trim();
            if (t.Length == 0) continue;
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                throw new InvalidDataException($"Not a pixel map or coefficient file (cannot read \"{t}\").");
            nums.Add(v);
        }
        if (nums.Count < 64) throw new InvalidDataException("The file has too few numbers for a pixel map.");
        for (int i = 1; i < nums.Count; i++)
            if (nums[i] <= nums[i - 1]) throw new InvalidDataException("The pixel map is not increasing.");
        var m = Regex.Match(Path.GetFileNameWithoutExtension(path), @"C-\d+");
        return new VendorCalibration
        {
            Kind = VendorCalibrationKind.PixelMap, SourcePath = path, PixelMap = nums.ToArray(),
            Description = $"k-linear pixel map, {nums.Count} samples, pixels {nums[0]:F1}..{nums[^1]:F1}" + (m.Success ? $", unit {m.Value}" : ""),
            SerialNumber = m.Success ? m.Value : null,
        };
    }

    static double[]? ParseCoefficients(string text)
    {
        var c = new double?[4];
        foreach (Match m in Regex.Matches(text, @"\bC([0-3])\s*[:=]\s*([-+]?[0-9]*\.?[0-9]+(?:[eE][-+]?[0-9]+)?)"))
            c[int.Parse(m.Groups[1].Value)] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return c.All(v => v.HasValue) ? c.Select(v => v!.Value).ToArray() : null;
    }

    static string DocxText(string path)
    {
        using var z = ZipFile.OpenRead(path);
        var entry = z.GetEntry("word/document.xml") ?? throw new InvalidDataException("Not a Word document.");
        using var r = new StreamReader(entry.Open());
        string xml = r.ReadToEnd();
        xml = Regex.Replace(xml, @"</w:p>", "\n");
        xml = Regex.Replace(xml, @"<w:tab/>", "\t");
        xml = Regex.Replace(xml, @"<[^>]+>", "");
        return System.Net.WebUtility.HtmlDecode(xml);
    }
}
