using SdOct.Core.Scan;

namespace SdOct.Core.Hardware;

public sealed class DaqOptions
{
    public string AoChannels { get; set; } = "Dev1/ao0:1";
    public string Counter { get; set; } = "Dev1/ctr0";
    public double DutyCycle { get; set; } = 0.0005;
    public double StartDelaySeconds { get; set; } = 1e-6;
    public double MinVolts { get; set; } = -10;
    public double MaxVolts { get; set; } = 10;
    public double WriteTimeoutSeconds { get; set; } = 10;
}

/// <summary>
/// C# port of Galvo_Init.vi: an AO task (sample clock, regenerating the scan waveform continuously, started by a
/// digital edge) and a counter output pulse train at the B-scan rate that triggers both the AO and the camera.
/// </summary>
public sealed class NiGalvoDriver : IGalvoDriver
{
    readonly DaqOptions _opt;
    NiDaqmx.Task? _ao, _co;

    public NiGalvoDriver(DaqOptions? options = null) => _opt = options ?? new DaqOptions();

    public ScanPlan Initialize(ScanSettings settings)
    {
        Stop();
        var plan = ScanPlanner.Plan(settings);
        var w = plan.ChannelsAsWritten;
        int len = w.Length;

        var ao = new NiDaqmx.Task("");
        try
        {
            ao.AddAOVoltage(_opt.AoChannels, _opt.MinVolts, _opt.MaxVolts);
            ao.SampleClockContinuous(plan.SampleClockRate);
            double actual = ao.SampleClockRate;
            var data = new double[len * 2];
            for (int i = 0; i < len; i++) { data[i] = w.Ch0[i]; data[len + i] = w.Ch1[i]; }
            ao.WriteAnalog(data, len, _opt.WriteTimeoutSeconds);
            ao.StartDelaySeconds(_opt.StartDelaySeconds);

            var co = new NiDaqmx.Task("");
            try
            {
                double ctrFreq = actual / plan.SamplesPerCycle;
                co.AddCOFrequency(_opt.Counter, ctrFreq, _opt.DutyCycle);
                co.ImplicitContinuous();
                // "Dev1/ctr0" -> "/Dev1/Ctr0InternalOutput"
                int slash = _opt.Counter.IndexOf('/');
                string dev = slash > 0 ? _opt.Counter[..slash] : "Dev1";
                string ctrName = _opt.Counter[(slash + 1)..];
                string term = $"/{dev}/{char.ToUpperInvariant(ctrName[0])}{ctrName[1..]}InternalOutput";
                ao.DigitalEdgeStartTrigger(term);
                plan.SampleClockRate = actual;
                plan.CounterFrequencyHz = ctrFreq;
            }
            catch { co.Dispose(); throw; }
            _ao = ao; _co = co;
        }
        catch { ao.Dispose(); throw; }
        return plan;
    }

    public void StartGalvoTask() => _ao?.Start();
    public void StartCounterTask() => _co?.Start();

    public void Stop()
    {
        // "DAQmx Stop Task" + "DAQmx Clear Task" for both tasks
        try { _ao?.Dispose(); } finally { _ao = null; }
        try { _co?.Dispose(); } finally { _co = null; }
    }

    public void Dispose() => Stop();
}

/// <summary>No-hardware stand-in: computes the plan only.</summary>
public sealed class SimulatedGalvoDriver : IGalvoDriver
{
    public ScanPlan? LastPlan { get; private set; }
    public ScanPlan Initialize(ScanSettings settings) => LastPlan = ScanPlanner.Plan(settings);
    public void StartGalvoTask() { }
    public void StartCounterTask() { }
    public void Stop() { }
    public void Dispose() { }
}
