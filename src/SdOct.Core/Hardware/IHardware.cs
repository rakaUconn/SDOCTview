using SdOct.Core.Scan;

namespace SdOct.Core.Hardware;

public interface IGalvoDriver : IDisposable
{
    /// <summary>Build the AO + counter tasks (Galvo_Init.vi). Tasks are armed but the counter is not started yet.</summary>
    ScanPlan Initialize(ScanSettings settings);
    /// <summary>"DAQmx Start Task" for the galvo task (waits for the counter trigger).</summary>
    void StartGalvoTask();
    /// <summary>"DAQmx Start Task" for the counter task: from now on B-scans are triggered.</summary>
    void StartCounterTask();
    void Stop();
}

public sealed class CameraConfig
{
    public string InterfaceName { get; set; } = "img0";
    public uint BScanWidth { get; set; } = 1000;
    public uint CameraSpeedHz { get; set; } = 50000;
    public double ExposureTimeUs { get; set; } = 100;
    public uint NumberOfBuffers { get; set; } = 3;
    public int RawAlineSize { get; set; } = 2048;
}

public sealed class CameraInfo
{
    public string TriggerMode = "";
    public string OutputMode = "";
    public double LinePeriodUs, ExposureTimeUs;
    public int RawAlineSize;
    public uint NumberOfBuffers;
}

public interface ICamera : IDisposable
{
    /// <summary>IMAQ_init_Octoplus_camera.vi: open, configure, program the camera and start the acquisition.</summary>
    CameraInfo Start(CameraConfig config);
    /// <summary>
    /// IMAQ Extract Buffer + IMAQ ImageToArray: wait for buffer <paramref name="bufferNumber"/> and copy it into
    /// <paramref name="frame"/> (BScanWidth x RawAlineSize, row-major U8). Returns the actual buffer number or -1 on timeout.
    /// </summary>
    long ExtractFrame(long bufferNumber, byte[] frame, int timeoutMs);
    void Stop();
}
