namespace SdOct.Core.Processing;

/// <summary>
/// En-face values of the 3D OCE branch of the main VI (one B-scan = the time series at one lateral position).
/// A-lines between the two phase-profile cursors are the time window; the surface depth is the peak of the window's
/// mean intensity profile inside [depthStart, depthStart+depthLength); the phase at that depth is unwrapped relative to
/// the first A-line and its minimum is the displacement value.
/// </summary>
public static class OceEnFace
{
    public static void Analyze(float[] intensity, float[] phase, int alines, int depth, int cursorA, int cursorB,
        int depthStart, int depthLength, out byte intensityU8, out double minPhase)
    {
        int x0 = Math.Clamp(Math.Min(cursorA, cursorB), 0, alines - 1);
        int x1 = Math.Clamp(Math.Max(cursorA, cursorB), x0 + 1, alines);
        int len = x1 - x0;
        int d0 = Math.Clamp(depthStart, 0, depth - 1);
        int d1 = Math.Clamp(depthStart + depthLength, d0 + 1, depth);

        var mean = new double[depth];
        for (int d = 0; d < depth; d++)
        {
            double s = 0;
            for (int a = x0; a < x1; a++) s += intensity[a * depth + d];
            mean[d] = s / len;
        }
        int peak = d0;
        for (int d = d0; d < d1; d++) if (mean[d] > mean[peak]) peak = d;
        intensityU8 = (byte)Math.Clamp(Math.Round(mean[peak], MidpointRounding.ToEven), 0, 255);

        var p = new double[len];
        for (int i = 0; i < len; i++) p[i] = phase[(x0 + i) * depth + peak];
        var u = PhaseTools.Unwrap(p);
        double first = u[0], min = double.MaxValue;
        for (int i = 0; i < len; i++) { double v = u[i] - first; if (v < min) min = v; }
        minPhase = min;
    }
}
