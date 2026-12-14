using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

internal static class ValheimMono
{
    private const string Runtime = "mono-2.0-bdwgc.dll";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport(Runtime, CallingConvention = CallingConvention.Cdecl)]
    private static extern void mono_set_assemblies_path([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Runtime, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mono_jit_init_version(string name, string version);

    [DllImport(Runtime, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr mono_domain_assembly_open(IntPtr domain, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Runtime, CallingConvention = CallingConvention.Cdecl)]
    private static extern int mono_jit_exec(IntPtr domain, IntPtr assembly, int count, IntPtr[] args);

    [DllImport(Runtime, CallingConvention = CallingConvention.Cdecl)]
    private static extern void mono_jit_cleanup(IntPtr domain);

    internal static int Run(string managed, string[] args)
    {
        string runtime = Path.Combine(Directory.GetParent(managed).Parent.FullName, "MonoBleedingEdge", "EmbedRuntime", Runtime);
        if (LoadLibrary(runtime) == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        mono_set_assemblies_path(managed);
        IntPtr domain = mono_jit_init_version("YNW verification", "v4.0.30319");
        if (domain == IntPtr.Zero) throw new Exception("Could not initialize Valheim's Mono.");
        // Mono expects UTF-8 arguments, including paths containing non-ASCII characters.
        var argv = new IntPtr[args.Length + 2];
        try
        {
            string program = Assembly.GetExecutingAssembly().Location;
            IntPtr assembly = mono_domain_assembly_open(domain, program);
            if (assembly == IntPtr.Zero) throw new Exception("Could not load verifier under Mono.");
            for (int i = 0; i <= args.Length; ++i)
            {
                var bytes = Encoding.UTF8.GetBytes((i == 0 ? program : args[i - 1]) + "\0");
                argv[i] = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, argv[i], bytes.Length);
            }
            return mono_jit_exec(domain, assembly, args.Length + 1, argv);
        }
        finally
        {
            mono_jit_cleanup(domain);
            foreach (IntPtr arg in argv) Marshal.FreeHGlobal(arg);
        }
    }
}
