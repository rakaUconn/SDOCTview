namespace SdOct.Core.Processing;

public enum PaletteScale { Linear, Quadratic, Logarithmic }

/// <summary>
/// 256-entry colour tables built exactly like the formula loops of the main VI (RGB packed as 0x00RRGGBB).
/// Speckle tables are green, phase tables are blue (negative) / black / red (positive).
/// </summary>
public static class Palettes
{
    static byte B(double v) => (byte)Math.Clamp(Math.Round(v, MidpointRounding.ToEven), 0, 255);
    static uint Rgb(double r, double g, double b) => ((uint)B(r) << 16) | ((uint)B(g) << 8) | B(b);

    public static uint[] Speckle(PaletteScale scale)
    {
        var p = new uint[256];
        for (int i = 0; i < 256; i++)
        {
            double g = scale switch
            {
                PaletteScale.Linear => i,
                PaletteScale.Quadratic => i * (double)i * 0.0039 + 1,
                _ => Math.Log(i + 1) * 45.98,
            };
            p[i] = Rgb(g / 4, g, g / 4);
        }
        return p;
    }

    /// <summary>Greyscale (the "RGB(i,i,i)" loop of the VI).</summary>
    public static uint[] Grey()
    {
        var p = new uint[256];
        for (int i = 0; i < 256; i++) p[i] = Rgb(i, i, i);
        return p;
    }

    public static uint[] Phase(PaletteScale scale)
    {
        // negative half: 127 entries (blue), reversed; entry 127 = black; positive half: 128 entries (red)
        double Level(int i, double k) => scale switch
        {
            PaletteScale.Linear => i * 2.0,
            PaletteScale.Quadratic => i * (double)i * k,
            _ => Math.Log(i + 1) * k,
        };
        double kNeg = scale == PaletteScale.Quadratic ? 0.016 : 52.64;
        double kPos = scale == PaletteScale.Quadratic ? 0.0158 : 52.55;
        var p = new uint[256];
        for (int k = 0; k < 127; k++)
        {
            double v = Level(126 - k, kNeg);
            p[k] = Rgb(v / 4, v / 4, v);
        }
        p[127] = 0;
        for (int j = 0; j < 128; j++)
        {
            double v = Level(j, kPos);
            p[128 + j] = Rgb(v, v / 4, v / 4);
        }
        return p;
    }
}
