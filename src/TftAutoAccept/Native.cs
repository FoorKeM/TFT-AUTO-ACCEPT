using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TftAutoAccept;

internal static class Folders
{
    public static string LocalData
    {
        get
        {
            string? value = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            return string.IsNullOrEmpty(value)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : value!;
        }
    }

    public static string TftLog => Path.Combine(LocalData, "TFT", "Saved", "Logs", "TFT.log");

    public static string OwnLogs => Path.Combine(LocalData, App.Name, "logs");
}

/// <summary>Llamadas de Windows sin equivalente ligero en .NET Framework.</summary>
internal static class Native
{
    private const int ErrorNoMoreFiles = 18;
    private const uint SnapshotProcesses = 0x2;
    private const uint Synchronize = 0x100000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr HeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public long CreationTime;
        public long AccessTime;
        public long WriteTime;
        public uint VolumeSerial;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    private sealed class ProcessHandle : WaitHandle
    {
        public ProcessHandle(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? title);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Primer proceso con ese nombre, o null. Lanza Win32Exception si falla la consulta.</summary>
    public static int? FindProcess(string name)
    {
        int? found = null;
        VisitProcesses((id, _, current) =>
        {
            if (!string.Equals(current, name, StringComparison.OrdinalIgnoreCase))
                return true;
            found = id;
            return false;
        });
        return found;
    }

    /// <summary>Recorre (pid, padre, nombre) hasta que visit devuelva false.</summary>
    public static void VisitProcesses(Func<int, int, string, bool> visit)
    {
        IntPtr snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == new IntPtr(-1))
            throw new Win32Exception();
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
            bool found = Process32First(snapshot, ref entry);
            while (found)
            {
                if (!visit((int)entry.ProcessId, (int)entry.ParentProcessId, entry.Name))
                    return;
                found = Process32Next(snapshot, ref entry);
            }
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorNoMoreFiles)
                throw new Win32Exception(error);
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>Señal del cierre de un proceso. Solo pide permiso de espera.</summary>
    public static WaitHandle OpenProcessExit(int processId)
    {
        IntPtr handle = OpenProcess(Synchronize, false, processId);
        if (handle == IntPtr.Zero)
            throw new Win32Exception();
        return new ProcessHandle(handle);
    }

    /// <summary>Identidad del archivo abierto: cambia si el juego crea un registro nuevo.</summary>
    public static (uint, ulong) FileIdentity(SafeFileHandle file)
    {
        if (!GetFileInformationByHandle(file, out FileInformation information))
            throw new Win32Exception();
        return (information.VolumeSerial, ((ulong)information.IndexHigh << 32) | information.IndexLow);
    }

    /// <summary>Hay una barra de tareas donde mostrar el icono.</summary>
    public static bool HasTaskbar() => FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;

    /// <summary>Permite que la instancia abierta pase al frente.</summary>
    public static void AllowForeground() => AllowSetForegroundWindow(-1);
}
