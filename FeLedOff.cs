// Turns off the lights on NVIDIA Founders Edition cards through NVAPI
//   FeLedOff.exe            lights off
//   FeLedOff.exe <0-100>    set the brightness
//   FeLedOff.exe /quiet     lights off at sign-in

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

static class FeLedOff
{
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr QueryInterface(uint id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InitFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EnumFn([Out] IntPtr[] handles, out int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GpuBufFn(IntPtr gpu, IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int BufFn(IntPtr buf);

    // Function IDs from the public NVAPI SDK (nvapi_interface.h)
    const uint ID_Initialize = 0x0150E828, ID_EnumPhysicalGPUs = 0xE5AC921F;
    const uint ID_ZonesGetControl = 0x3DBF5764, ID_ZonesSetControl = 0x197D065E;
    const uint ID_QueryIllumSupport = 0xA629DA31, ID_SetIllum = 0x0254A187;

    // NV_GPU_CLIENT_ILLUM_ZONE_CONTROL_PARAMS_V1
    const int CTRL_SIZE = 6476, CTRL_HDR = 76, CTRL_STRIDE = 200, CTRL_DATA = 8;

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "FeLedOff";
    const string Title = "FE LED Off";

    static int BrightOffset(int type)
    {
        switch (type)
        {
            case 1: return 3;   
            case 2: return 0;   
            case 3: return 4;   
            case 4: return 0;
            default: return -1;
        }
    }

    static int Main(string[] args)
    {
        bool ask = args.Length == 0, quiet = false;
        int target = 0;
        if (args.Length == 1 && args[0].ToLowerInvariant() == "/quiet") quiet = true;
        else if (args.Length == 1 && int.TryParse(args[0], out target) && target >= 0 && target <= 100) { }
        else if (!ask)
        {
            MessageBoxW(IntPtr.Zero, "Usage: FeLedOff.exe [0-100]", Title, 0x40);
            return 2;
        }

        int rc = 1;
        for (int i = 0, tries = quiet ? 20 : 1; i < tries; i++)
        {
            if (i > 0) Thread.Sleep(3000);
            try { rc = Apply(target); } catch { rc = 1; }
            if (rc == 0) break;
        }
        if (!ask) return rc;

        if (rc != 0)
        {
            MessageBoxW(IntPtr.Zero, "Could not turn the lights off.\n\nThis needs an NVIDIA Founders Edition card and the NVIDIA driver.", Title, 0x10);
            return rc;
        }

        bool yes = MessageBoxW(IntPtr.Zero, "The lights are off.\n\nTurn them off automatically every time you sign in?\n\n(No removes it from startup.)", Title, 0x24) == 6;
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (yes) key.SetValue(RunName, "\"" + Assembly.GetExecutingAssembly().Location + "\" /quiet");
            else key.DeleteValue(RunName, false);
        }
        return 0;
    }

    static T Fn<T>(uint id) where T : class
    {
        IntPtr p = QueryInterface(id);
        return p == IntPtr.Zero ? null : (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
    }

    static void Init(IntPtr p, int size)
    {
        for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0);
        Marshal.WriteInt32(p, 0, size | (1 << 16));   // struct size + version 1
    }

    static int Apply(int target)
    {
        InitFn init = Fn<InitFn>(ID_Initialize);
        EnumFn enumGpus = Fn<EnumFn>(ID_EnumPhysicalGPUs);
        if (init == null || enumGpus == null || init() != 0) return 1;

        IntPtr[] gpus = new IntPtr[64]; int count;
        if (enumGpus(gpus, out count) != 0) return 1;

        bool any = false;
        for (int g = 0; g < count; g++)
            if (SetZones(gpus[g], target) || SetLegacy(gpus[g], target)) any = true;
        return any ? 0 : 1;
    }

    static bool SetZones(IntPtr gpu, int target)
    {
        GpuBufFn getCtrl = Fn<GpuBufFn>(ID_ZonesGetControl), setCtrl = Fn<GpuBufFn>(ID_ZonesSetControl);
        if (getCtrl == null || setCtrl == null) return false;

        IntPtr ctrl = Marshal.AllocHGlobal(CTRL_SIZE);
        try
        {
            Init(ctrl, CTRL_SIZE);
            if (getCtrl(gpu, ctrl) != 0) return false;

            int zones = Math.Min(Marshal.ReadInt32(ctrl, 8), 32), changed = 0;
            for (int z = 0; z < zones; z++)
            {
                int rec = CTRL_HDR + z * CTRL_STRIDE;
                int off = BrightOffset(Marshal.ReadInt32(ctrl, rec));
                if (off < 0) continue;
                Marshal.WriteInt32(ctrl, rec + 4, 0);   // manual mode
                Marshal.WriteByte(ctrl, rec + CTRL_DATA + off, (byte)target);
                changed++;
            }
            return changed > 0 && setCtrl(gpu, ctrl) == 0;
        }
        finally { Marshal.FreeHGlobal(ctrl); }
    }

    static bool SetLegacy(IntPtr gpu, int target)
    {
        BufFn query = Fn<BufFn>(ID_QueryIllumSupport), set = Fn<BufFn>(ID_SetIllum);
        if (query == null || set == null) return false;

        IntPtr p = Marshal.AllocHGlobal(24);
        bool any = false;
        try
        {
            for (int attr = 0; attr <= 1; attr++)
            {
                Init(p, 24); Marshal.WriteIntPtr(p, 8, gpu); Marshal.WriteInt32(p, 16, attr);
                if (query(p) != 0 || Marshal.ReadInt32(p, 20) == 0) continue;   // not supported
                Init(p, 24); Marshal.WriteIntPtr(p, 8, gpu); Marshal.WriteInt32(p, 16, attr);
                Marshal.WriteInt32(p, 20, target);
                if (set(p) == 0) any = true;
            }
        }
        finally { Marshal.FreeHGlobal(p); }
        return any;
    }
}
