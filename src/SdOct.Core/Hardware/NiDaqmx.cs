using System.Runtime.InteropServices;
using System.Text;

namespace SdOct.Core.Hardware;

public sealed class NiException : Exception
{
    public int Code { get; }
    public NiException(string api, int code, string message) : base($"{api} failed ({code}): {message}") => Code = code;
}

/// <summary>Minimal NI-DAQmx C API (nicaiu.dll) wrapper; constants from NIDAQmx.h.</summary>
internal static class NiDaqmx
{
    const string Dll = "nicaiu.dll";
    public const int Val_Volts = 10348, Val_Rising = 10280, Val_ContSamps = 10123, Val_Seconds = 10364,
        Val_Hz = 10373, Val_Low = 10214, Val_GroupByChannel = 0;

    [DllImport(Dll, CharSet = CharSet.Ansi)] static extern int DAQmxCreateTask(string name, out IntPtr task);
    [DllImport(Dll)] static extern int DAQmxStartTask(IntPtr task);
    [DllImport(Dll)] static extern int DAQmxStopTask(IntPtr task);
    [DllImport(Dll)] static extern int DAQmxClearTask(IntPtr task);
    [DllImport(Dll, CharSet = CharSet.Ansi)]
    static extern int DAQmxCreateAOVoltageChan(IntPtr task, string chan, string name, double min, double max, int units, string? scale);
    [DllImport(Dll, CharSet = CharSet.Ansi)]
    static extern int DAQmxCreateCOPulseChanFreq(IntPtr task, string counter, string name, int units, int idleState,
        double initialDelay, double freq, double duty);
    [DllImport(Dll, CharSet = CharSet.Ansi)]
    static extern int DAQmxCfgSampClkTiming(IntPtr task, string? source, double rate, int activeEdge, int sampleMode, ulong sampsPerChan);
    [DllImport(Dll)] static extern int DAQmxCfgImplicitTiming(IntPtr task, int sampleMode, ulong sampsPerChan);
    [DllImport(Dll, CharSet = CharSet.Ansi)] static extern int DAQmxCfgDigEdgeStartTrig(IntPtr task, string source, int edge);
    [DllImport(Dll)] static extern unsafe int DAQmxWriteAnalogF64(IntPtr task, int n, uint autoStart, double timeout,
        uint layout, double* data, out int written, IntPtr reserved);
    [DllImport(Dll)] static extern int DAQmxGetSampClkRate(IntPtr task, out double rate);
    [DllImport(Dll)] static extern int DAQmxSetStartTrigDelay(IntPtr task, double v);
    [DllImport(Dll)] static extern int DAQmxSetStartTrigDelayUnits(IntPtr task, int v);
    [DllImport(Dll, CharSet = CharSet.Ansi)] static extern int DAQmxGetExtendedErrorInfo(StringBuilder buf, uint size);

    static void Check(string api, int rc)
    {
        if (rc == 0) return;
        var sb = new StringBuilder(2048);
        DAQmxGetExtendedErrorInfo(sb, (uint)sb.Capacity);
        if (rc < 0) throw new NiException(api, rc, sb.ToString());
        // warnings are tolerated
    }

    public sealed class Task : IDisposable
    {
        public IntPtr Handle;
        bool _disposed;
        public Task(string name) => Check("DAQmxCreateTask", DAQmxCreateTask(name, out Handle));
        public void Start() => Check("DAQmxStartTask", DAQmxStartTask(Handle));
        public void Stop() { if (!_disposed) Check("DAQmxStopTask", DAQmxStopTask(Handle)); }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DAQmxStopTask(Handle);
            DAQmxClearTask(Handle);
        }

        public void AddAOVoltage(string chans, double min, double max) =>
            Check("DAQmxCreateAOVoltageChan", DAQmxCreateAOVoltageChan(Handle, chans, "", min, max, Val_Volts, null));
        public void AddCOFrequency(string counter, double freq, double duty) =>
            Check("DAQmxCreateCOPulseChanFreq", DAQmxCreateCOPulseChanFreq(Handle, counter, "", Val_Hz, Val_Low, 0.0, freq, duty));
        public void SampleClockContinuous(double rate) =>
            Check("DAQmxCfgSampClkTiming", DAQmxCfgSampClkTiming(Handle, null, rate, Val_Rising, Val_ContSamps, 1000));
        public void ImplicitContinuous() =>
            Check("DAQmxCfgImplicitTiming", DAQmxCfgImplicitTiming(Handle, Val_ContSamps, 1000));
        public double SampleClockRate { get { Check("DAQmxGetSampClkRate", DAQmxGetSampClkRate(Handle, out var r)); return r; } }
        public void StartDelaySeconds(double s)
        {
            Check("DAQmxSetStartTrigDelayUnits", DAQmxSetStartTrigDelayUnits(Handle, Val_Seconds));
            Check("DAQmxSetStartTrigDelay", DAQmxSetStartTrigDelay(Handle, s));
        }
        public void DigitalEdgeStartTrigger(string source) =>
            Check("DAQmxCfgDigEdgeStartTrig", DAQmxCfgDigEdgeStartTrig(Handle, source, Val_Rising));

        /// <summary>Write N samples per channel; channels grouped by channel (all ch0 samples, then ch1...).</summary>
        public unsafe void WriteAnalog(double[] groupedByChannel, int samplesPerChannel, double timeout)
        {
            fixed (double* p = groupedByChannel)
                Check("DAQmxWriteAnalogF64", DAQmxWriteAnalogF64(Handle, samplesPerChannel, 0, timeout, Val_GroupByChannel, p, out _, IntPtr.Zero));
        }
    }
}
