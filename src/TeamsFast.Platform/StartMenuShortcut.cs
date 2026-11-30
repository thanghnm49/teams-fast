using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TeamsFast.Platform;

/// <summary>
/// Windows only delivers toasts for an unpackaged desktop app (and lists it under Settings → Notifications) when a Start-menu
/// shortcut carries the same AppUserModelID the app uses. This creates that shortcut in the user's profile (no admin rights).
/// </summary>
[SupportedOSPlatform("windows")]
public static class StartMenuShortcut
{
    /// <summary>Creates or repairs <c>%APPDATA%\Microsoft\Windows\Start Menu\Programs\{name}.lnk</c>. Returns false when it could not.</summary>
    public static bool EnsureExists(string name, string targetPath, string appUserModelId)
    {
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (string.IsNullOrEmpty(dir) || !File.Exists(targetPath))
            {
                return false;
            }

            var lnk = Path.Combine(dir, name + ".lnk");
            if (File.Exists(lnk) && TargetMatches(lnk, targetPath))
            {
                return true;
            }

            Directory.CreateDirectory(dir);
            var link = (IShellLinkW)new ShellLink();
            link.SetPath(targetPath);
            link.SetWorkingDirectory(Path.GetDirectoryName(targetPath) ?? string.Empty);
            link.SetDescription(name);
            link.SetIconLocation(targetPath, 0);

            var store = (IPropertyStore)link;
            var key = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
            var value = PropVariant.FromString(appUserModelId);
            try
            {
                store.SetValue(ref key, ref value);
                store.Commit();
            }
            finally
            {
                value.Clear();
            }

            ((IPersistFile)link).Save(lnk, true);
            return true;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            return false;
        }
    }

    private static bool TargetMatches(string lnk, string targetPath)
    {
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(lnk, 0);
            var buffer = new char[520];
            link.GetPath(buffer, buffer.Length, IntPtr.Zero, 0);
            var current = new string(buffer).TrimEnd('\0');
            return string.Equals(current, targetPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (COMException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid Fmtid = fmtid;
        public uint Pid = pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)]
        private ushort _vt;

        [FieldOffset(8)]
        private IntPtr _ptr;

        public static PropVariant FromString(string s) => new() { _vt = 31 /* VT_LPWSTR */, _ptr = Marshal.StringToCoTaskMemUni(s) };

        public void Clear()
        {
            if (_ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(_ptr);
                _ptr = IntPtr.Zero;
            }
        }
    }

#pragma warning disable SYSLIB1096 // A handful of calls once per run; classic COM interop is simpler than GeneratedComInterface here.
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] file, int max, IntPtr findData, uint flags);

        void GetIDList(out IntPtr pidl);

        void SetIDList(IntPtr pidl);

        void GetDescription([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] name, int max);

        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);

        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] dir, int max);

        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);

        void GetArguments([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] args, int max);

        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);

        void GetHotkey(out short hotkey);

        void SetHotkey(short hotkey);

        void GetShowCmd(out int showCmd);

        void SetShowCmd(int showCmd);

        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] path, int max, out int icon);

        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int icon);

        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);

        void Resolve(IntPtr hwnd, uint flags);

        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010B-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);

        [PreserveSig]
        int IsDirty();

        void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);

        void Save([MarshalAs(UnmanagedType.LPWStr)] string fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);

        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);

        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint count);

        void GetAt(uint index, out PropertyKey key);

        void GetValue(ref PropertyKey key, out PropVariant value);

        void SetValue(ref PropertyKey key, ref PropVariant value);

        void Commit();
    }
#pragma warning restore SYSLIB1096
}
