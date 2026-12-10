using System.Runtime.InteropServices;
using System.Text;

namespace SdOct.Core.Hardware;

/// <summary>Minimal NI-IMAQ C API (imaq.dll) wrapper; constants from niimaq.h.</summary>
internal static class NiImaq
{
    const string Dll = "imaq.dll";
    const uint IMG_BASE = 0x3FF60000;
    public const uint ATTR_BYTESPERPIXEL = IMG_BASE + 0x0067, ATTR_ACQWINDOW_WIDTH = IMG_BASE + 0x006A,
        ATTR_ACQWINDOW_HEIGHT = IMG_BASE + 0x006B, ATTR_ROWPIXELS = IMG_BASE + 0x00C1;
    public const uint TRIG_ACTION_BUFFER = 3, TRIG_POLAR_ACTIVEH = 0, TRIG_POLAR_ACTIVEL = 1;
    public const int SIGNAL_EXTERNAL = 0;
    public const uint HOST_FRAME = 0;

    [DllImport(Dll, CharSet = CharSet.Ansi)] static extern int imgInterfaceOpen(string name, out uint ifid);
    [DllImport(Dll)] static extern int imgSessionOpen(uint ifid, out uint sid);
    [DllImport(Dll)] static extern int imgClose(uint id, uint freeResources);
    [DllImport(Dll)] static extern unsafe int imgRingSetup(uint sid, uint n, IntPtr* bufs, uint skip, uint startNow);
    [DllImport(Dll)] static extern int imgSessionConfigureROI(uint sid, uint top, uint left, uint height, uint width);
    [DllImport(Dll)] static extern int imgSessionStartAcquisition(uint sid);
    [DllImport(Dll)] static extern int imgSessionStopAcquisition(uint sid);
    [DllImport(Dll)] static extern int imgCreateBuffer(uint sid, uint where, uint size, out IntPtr addr);
    [DllImport(Dll)] static extern int imgDisposeBuffer(IntPtr addr);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int imgSetAttribute2(uint id, uint attr, uint value);
    [DllImport(Dll)] static extern int imgGetAttribute(uint id, uint attr, out uint value);
    [DllImport(Dll)] static extern int imgSessionTriggerConfigure2(uint sid, int type, uint num, uint polarity, uint timeout, uint action);
    [DllImport(Dll)] static extern unsafe int imgSessionSerialWrite(uint sid, byte* buf, ref uint size, uint timeout);
    [DllImport(Dll)] static extern unsafe int imgSessionSerialRead(uint sid, byte* buf, ref uint size, uint timeout);
    [DllImport(Dll)] static extern int imgSessionExamineBuffer2(uint sid, uint which, out uint number, out IntPtr addr);
    [DllImport(Dll)] static extern int imgSessionReleaseBuffer(uint sid);
    [DllImport(Dll)] static extern int imgShowError(int err, StringBuilder text);

    static void Check(string api, int rc)
    {
        if (rc == 0) return;
        var sb = new StringBuilder(512);
        imgShowError(rc, sb);
        throw new NiException(api, rc, sb.ToString());
    }

    public sealed class Session : IDisposable
    {
        uint _iface, _sid;
        readonly List<IntPtr> _buffers = new();
        readonly object _gate = new();     // serialises buffer access (Extract) against disposal
        volatile bool _open;
        public int BufferBytes { get; private set; }
        public int RowPixels { get; private set; }
        public int BytesPerPixel { get; private set; }

        public void Open(string name)
        {
            Check("imgInterfaceOpen", imgInterfaceOpen(name, out _iface));
            Check("imgSessionOpen", imgSessionOpen(_iface, out _sid));
            _open = true;
        }

        public void SetAcquisitionWindow(uint width, uint height)
        {
            Check("imgSetAttribute2(width)", imgSetAttribute2(_sid, ATTR_ACQWINDOW_WIDTH, width));
            Check("imgSetAttribute2(height)", imgSetAttribute2(_sid, ATTR_ACQWINDOW_HEIGHT, height));
            Check("imgSessionConfigureROI", imgSessionConfigureROI(_sid, 0, 0, height, width));
            Check("imgGetAttribute(rowpixels)", imgGetAttribute(_sid, ATTR_ROWPIXELS, out var rp));
            Check("imgGetAttribute(bpp)", imgGetAttribute(_sid, ATTR_BYTESPERPIXEL, out var bpp));
            RowPixels = (int)rp; BytesPerPixel = (int)bpp;
            BufferBytes = RowPixels * (int)height * BytesPerPixel;
        }

        /// <summary>Allocate <paramref name="count"/> host frames and set up a continuous ring acquisition.</summary>
        public unsafe void ConfigureRing(uint count)
        {
            var list = new IntPtr[count];
            for (int i = 0; i < count; i++)
            {
                Check("imgCreateBuffer", imgCreateBuffer(_sid, HOST_FRAME, (uint)BufferBytes, out list[i]));
                _buffers.Add(list[i]);
            }
            fixed (IntPtr* p = list)
                Check("imgRingSetup", imgRingSetup(_sid, count, p, 0, 0));
        }

        public void ConfigureExternalTrigger(bool rising, uint timeoutMs) =>
            Check("imgSessionTriggerConfigure2", imgSessionTriggerConfigure2(_sid, SIGNAL_EXTERNAL, 0,
                rising ? TRIG_POLAR_ACTIVEH : TRIG_POLAR_ACTIVEL, timeoutMs, TRIG_ACTION_BUFFER));

        public string SerialQuery(string command, uint timeoutMs)
        {
            SerialWrite(command, timeoutMs);
            return SerialRead(timeoutMs);
        }

        public unsafe void SerialWrite(string command, uint timeoutMs)
        {
            var bytes = Encoding.ASCII.GetBytes(command);
            uint n = (uint)bytes.Length;
            fixed (byte* p = bytes) Check("imgSessionSerialWrite", imgSessionSerialWrite(_sid, p, ref n, timeoutMs));
        }

        public unsafe string SerialRead(uint timeoutMs)
        {
            var buf = new byte[512];
            uint n = (uint)buf.Length;
            fixed (byte* p = buf) Check("imgSessionSerialRead", imgSessionSerialRead(_sid, p, ref n, timeoutMs));
            return Encoding.ASCII.GetString(buf, 0, (int)n);
        }

        public void Start() => Check("imgSessionStartAcquisition", imgSessionStartAcquisition(_sid));

        /// <summary>Examine buffer <paramref name="which"/>, copy the frame (without row padding) and release it.</summary>
        public unsafe long Extract(long which, byte[] dest, int width, int height)
        {
            lock (_gate)
            {
                if (!_open) throw new NiException("Extract", -1, "session closed");
                Check("imgSessionExamineBuffer2", imgSessionExamineBuffer2(_sid, (uint)which, out uint actual, out IntPtr addr));
                try
                {
                    byte* src = (byte*)addr;
                    int pitch = RowPixels * BytesPerPixel;
                    if (pitch == width) Marshal.Copy(addr, dest, 0, width * height);
                    else for (int r = 0; r < height; r++) Marshal.Copy((IntPtr)(src + (long)r * pitch), dest, r * width, width);
                }
                finally { imgSessionReleaseBuffer(_sid); }
                return actual;
            }
        }

        /// <summary>Stops the acquisition; a blocked Extract returns with an error. Does not free anything.</summary>
        public void Abort()
        {
            if (_open) imgSessionStopAcquisition(_sid);
        }

        public void Dispose()
        {
            if (!_open) return;
            Abort();                       // unblock a pending Extract before waiting for the lock
            lock (_gate)
            {
                if (!_open) return;
                _open = false;
                foreach (var b in _buffers) imgDisposeBuffer(b);
                _buffers.Clear();
                imgClose(_sid, 1);
                imgClose(_iface, 1);
            }
        }
    }
}
