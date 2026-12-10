using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SdOct.Core;

/// <summary>Resolves the native DLLs shipped next to the assemblies (OCTLib_64.dll, sdoctgpu.dll); one resolver per assembly.</summary>
static class NativeLoader
{
    [ModuleInitializer]
    internal static void Init() =>
        NativeLibrary.SetDllImportResolver(typeof(NativeLoader).Assembly, Resolve);

    static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        string file = name switch
        {
            "OCTLib_64.dll" => "OCTLib_64.dll",
            "sdoctgpu" => "sdoctgpu.dll",
            _ => "",
        };
        if (file.Length == 0) return IntPtr.Zero;
        var local = Path.Combine(AppContext.BaseDirectory, file);
        return File.Exists(local) ? NativeLibrary.Load(local) : IntPtr.Zero;
    }
}
