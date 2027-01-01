using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TftAutoAccept.Tests;

/// <summary>
/// Prueba el EXE final en escritorios de Windows propios que nunca se muestran,
/// para no interrumpir una partida. Uno incluye una barra de tareas simulada
/// que acepta iconos, así se comprueba la bandeja sin tocar la del usuario.
/// </summary>
internal static class SmokeExe
{
    public static int Run(string executable)
    {
        executable = Path.GetFullPath(executable);
        string folder = Path.Combine(Path.GetDirectoryName(executable)!, "smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        // Carpeta vacía: el EXE no encuentra Riot Client ni TFT, y no toca el registro del usuario.
        Environment.SetEnvironmentVariable("LOCALAPPDATA", folder);
        var failures = new List<string>();
        using var plain = new HiddenDesktop(taskbar: false);
        using var full = new HiddenDesktop(taskbar: true);

        var jobs = new List<(string, Action)>
        {
            ("interfaz sin barra de tareas", () => Check(plain, executable, folder, "ui-plain", "--check-ui")),
            ("interfaz con bandeja", () => Check(full, executable, folder, "ui-full", "--check-ui")),
            ("error interno sin bandeja", () => Check(plain, executable, folder, "error-plain", "--check-error")),
            ("error interno con bandeja", () => Check(full, executable, folder, "error-full", "--check-error")),
            ("uso completo e instancia única", () => WholeSession(full, executable, folder)),
            ("cierre con TFT, desactivado", () => GameExit(full, executable, folder, "")),
            ("cierre con TFT, activado en la bandeja", () => GameExit(full, executable, folder, "hide")),
            ("trabajador sin respuesta", () => Hang(plain, executable, folder)),
        };
        foreach (string name in Diagnostics.RuntimeCases)
            jobs.Add((name, () => Check(full, executable, folder, name, "--check-runtime", name)));

        var threads = jobs.Select(job => new Thread(() =>
        {
            try
            {
                job.Item2();
            }
            catch (Exception error)
            {
                lock (failures)
                    failures.Add($"{job.Item1}: {error.Message}");
            }
        })).ToList();
        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        failures.ForEach(failure => Console.WriteLine("FALLO " + failure));
        if (full.IconsAdded == 0)
            failures.Add("La barra simulada no recibió ningún icono");
        Console.WriteLine($"EXE: {jobs.Count} comprobaciones, {failures.Count} fallos. Informes: {folder}");
        return failures.Count == 0 ? 0 : 1;
    }

    private static void Check(HiddenDesktop desktop, string executable, string folder, string name, string mode, string extra = "")
    {
        string report = Path.Combine(folder, name + ".json");
        using DesktopProcess process = desktop.Start(executable, $"{mode} \"{report}\" {extra}".Trim());
        int? code = process.Wait(45);
        string contents = File.Exists(report) ? File.ReadAllText(report) : "sin informe";
        lock (Console.Out)
            Console.WriteLine(name + " " + string.Join(" ", contents.Split('\n').Select(line => line.Trim())));
        Assert.Equal(0, code, contents);
        AssertNoChildren(process);
    }

    /// <summary>Con el juego abierto sigue en marcha; al cerrarse el juego, sale solo.</summary>
    private static void GameExit(HiddenDesktop desktop, string executable, string folder, string option)
    {
        using System.Diagnostics.Process game = Helper.Start();
        try
        {
            using DesktopProcess process = desktop.Start(executable,
                $"--check-game-exit \"{Path.Combine(folder, "game-exit.json")}\" {game.Id} {option}".Trim());
            Assert.Equal(null, process.Wait(4), "Salió con el juego abierto");
            Helper.Stop(game);
            Assert.Equal(0, process.Wait(10), "No salió al cerrarse el juego");
            AssertNoChildren(process);
        }
        finally
        {
            Helper.Stop(game);
        }
    }

    /// <summary>Debe terminar por sí solo, con código 1, al vencer el plazo de cinco segundos.</summary>
    private static void Hang(HiddenDesktop desktop, string executable, string folder)
    {
        using DesktopProcess process = desktop.Start(executable, $"--check-hang \"{Path.Combine(folder, "hang.json")}\"");
        Assert.Equal(1, process.Wait(15), "El proceso quedó abierto");
    }

    /// <summary>
    /// Windows reutiliza los PID: un proceso anterior al EXE puede conservar como
    /// padre ese mismo número sin ser suyo. Solo cuentan los creados después.
    /// </summary>
    private static void AssertNoChildren(DesktopProcess process)
    {
        var children = new List<string>();
        Native.VisitProcesses((id, owner, name) =>
        {
            if (owner == process.Id)
            {
                if (process.Earlier.Contains(id))
                    Console.WriteLine($"PID reutilizado: {name} ya existía antes del EXE");
                else
                    children.Add(name);
            }
            return true;
        });
        Assert.Equal("", string.Join(", ", children), "Procesos residuales");
    }

    /// <summary>Como lo usa una persona: abrir, ocultar, abrir otra vez, y salir con la X.</summary>
    private static void WholeSession(HiddenDesktop desktop, string executable, string folder)
    {
        bool running = Mutex.TryOpenExisting(@"Local\TFT-AUTO-ACCEPT", out Mutex? existing);
        existing?.Dispose();
        if (running)
        {
            Console.WriteLine("Instancia única: omitida, el programa ya está abierto en este equipo");
            return;
        }
        using DesktopProcess first = desktop.Start(executable, "");
        bool Visible() => desktop.Run(() => DesktopWindows.Find(first.Id, App.Name) is var window
            && window != IntPtr.Zero && DesktopWindows.IsWindowVisible(window));
        Assert.Eventually(Visible, "No se abrió la ventana", 15);

        desktop.Run(() => Answer(first.Id, "Ocultar en bandeja"));
        Assert.Eventually(() => !Visible(), "No se ocultó");
        Assert.Equal(null, first.Wait(0.5), "Ocultar cerró el programa");

        using (DesktopProcess second = desktop.Start(executable, ""))
            Assert.Equal(0, second.Wait(15), "La segunda copia no terminó");
        Assert.Eventually(Visible, "La segunda copia no mostró la primera");

        desktop.Run(() => Answer(first.Id, "Salir"));
        Assert.Equal(0, first.Wait(10), "Salir no terminó el proceso");
        AssertNoChildren(first);
        Assert.True(File.Exists(Path.Combine(folder, App.Name, "logs", App.Name + ".log")), "Sin registro propio");

        // Cierre de sesión de Windows: salir sin preguntar.
        using DesktopProcess last = desktop.Start(executable, "");
        IntPtr main = IntPtr.Zero;
        Assert.Eventually(() => desktop.Run(() => main = DesktopWindows.Find(last.Id, App.Name)) != IntPtr.Zero, "No se abrió otra vez", 15);
        Assert.True(desktop.Run(() => DesktopWindows.EndSession(main)), "Impidió cerrar la sesión");
        Assert.Equal(0, last.Wait(10), "No terminó al cerrar la sesión");
    }

    /// <summary>Cierra con la X y pulsa una respuesta.</summary>
    private static bool Answer(int process, string button)
    {
        DesktopWindows.PostMessage(DesktopWindows.Find(process, App.Name), DesktopWindows.SystemCommand,
            DesktopWindows.CloseCommand, IntPtr.Zero);
        IntPtr target = IntPtr.Zero;
        Assert.Eventually(() =>
        {
            IntPtr dialog = DesktopWindows.Find(process, "Cerrar " + App.Name);
            if (dialog != IntPtr.Zero)
                target = DesktopWindows.FindWindowEx(dialog, IntPtr.Zero, null, button);
            return target != IntPtr.Zero;
        }, "No apareció la pregunta de cierre");
        return DesktopWindows.PostMessage(target, DesktopWindows.Click, IntPtr.Zero, IntPtr.Zero);
    }
}

internal static class DesktopWindows
{
    public const uint SystemCommand = 0x112;
    public static readonly IntPtr CloseCommand = new(0xF060); // La X de la ventana.
    public const uint Click = 0xF5;

    /// <summary>Envía lo mismo que Windows al cerrar la sesión. Devuelve si la aplicación lo permitió.</summary>
    public static bool EndSession(IntPtr window)
    {
        bool allowed = SendMessage(window, 0x11, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero;
        SendMessage(window, 0x16, new IntPtr(allowed ? 1 : 0), IntPtr.Zero);
        return allowed;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wide, IntPtr parameter);

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

    /// <summary>Ventana superior del proceso con ese título, en el escritorio del hilo.</summary>
    public static IntPtr Find(int process, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumThreadDesktopWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out int owner);
            var text = new StringBuilder(200);
            GetWindowText(window, text, text.Capacity);
            if (owner != process || text.ToString() != title)
                return true;
            found = window;
            return false;
        });
        return found;
    }

    private static void EnumThreadDesktopWindows(EnumWindowsCallback callback) =>
        EnumDesktopWindows(GetThreadDesktop(GetCurrentThreadId()), callback, IntPtr.Zero);

    [DllImport("user32.dll")]
    private static extern bool EnumDesktopWindows(IntPtr desktop, EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(int thread);

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(IntPtr window, out int process);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string title);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr window, uint message, IntPtr wide, IntPtr parameter);
}

internal sealed class DesktopProcess : IDisposable
{
    private readonly IntPtr handle;

    public DesktopProcess(IntPtr handle, int id, HashSet<int> earlier)
    {
        this.handle = handle;
        Id = id;
        Earlier = earlier;
    }

    /// <summary>Procesos que ya existían al iniciar este.</summary>
    public HashSet<int> Earlier { get; }

    public int Id { get; }

    /// <summary>Código de salida, o null si sigue abierto.</summary>
    public int? Wait(double seconds)
    {
        if (WaitForSingleObject(handle, (uint)(seconds * 1000)) != 0)
            return null;
        GetExitCodeProcess(handle, out int code);
        return code;
    }

    public void Dispose()
    {
        if (Wait(0) == null)
            TerminateProcess(handle, 99); // Solo un EXE iniciado por esta prueba.
        CloseHandle(handle);
    }

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr handle, out int code);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr handle, int code);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

internal sealed class HiddenDesktop : IDisposable
{
    private const uint AllAccess = 0x1FF;
    private const uint CopyData = 0x4A;
    private const uint Quit = 0x12;

    private delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wide, IntPtr parameter);

    private readonly string name = "TFT-AutoAccept-Test-" + Guid.NewGuid().ToString("N");
    private readonly IntPtr desktop;
    private readonly WindowProcedure procedure; // Evita que se libere mientras Windows la usa.
    private readonly Thread? taskbar;
    private int taskbarThread;
    private int icons;

    public HiddenDesktop(bool taskbar)
    {
        procedure = HandleMessage;
        desktop = CreateDesktop(name, null, IntPtr.Zero, 0, AllAccess, IntPtr.Zero);
        if (desktop == IntPtr.Zero)
            throw new Win32Exception();
        if (!taskbar)
            return;
        using var ready = new ManualResetEventSlim(false);
        Exception? failure = null;
        this.taskbar = new Thread(() =>
        {
            try
            {
                Attach();
                CreateTaskbar();
                taskbarThread = GetCurrentThreadId();
            }
            catch (Exception error)
            {
                failure = error;
                return;
            }
            finally
            {
                ready.Set();
            }
            while (GetMessage(out Message message, IntPtr.Zero, 0, 0) > 0)
                DispatchMessage(ref message);
        }) { IsBackground = true };
        this.taskbar.Start();
        ready.Wait();
        if (failure != null)
            throw failure;
    }

    public int IconsAdded => Volatile.Read(ref icons);

    private void Attach()
    {
        if (!SetThreadDesktop(desktop))
            throw new Win32Exception();
    }

    private void CreateTaskbar()
    {
        var description = new WindowClass
        {
            Size = Marshal.SizeOf(typeof(WindowClass)),
            Procedure = Marshal.GetFunctionPointerForDelegate(procedure),
            Instance = GetModuleHandle(null),
            ClassName = "Shell_TrayWnd",
        };
        if (RegisterClassEx(ref description) == 0
            || CreateWindowEx(0, "Shell_TrayWnd", "", 0, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, description.Instance, IntPtr.Zero) == IntPtr.Zero)
            throw new Win32Exception();
    }

    private IntPtr HandleMessage(IntPtr window, uint message, IntPtr wide, IntPtr parameter)
    {
        if (message != CopyData)
            return DefWindowProc(window, message, wide, parameter);
        Interlocked.Increment(ref icons);
        return new IntPtr(1); // Icono aceptado.
    }

    /// <summary>Ejecuta la función en un hilo de este escritorio.</summary>
    public T Run<T>(Func<T> function)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                Attach();
                result = function();
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.Start();
        thread.Join();
        return failure == null ? result : throw failure;
    }

    public DesktopProcess Start(string executable, string arguments)
    {
        var earlier = new HashSet<int>();
        Native.VisitProcesses((id, _, _) =>
        {
            earlier.Add(id);
            return true;
        });
        var startup = new StartupInformation { Size = Marshal.SizeOf(typeof(StartupInformation)), Desktop = @"WinSta0\" + name };
        var command = new StringBuilder($"\"{executable}\" {arguments}".Trim(), 2048);
        if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref startup, out ProcessInformation created))
            throw new Win32Exception();
        CloseHandle(created.Thread);
        return new DesktopProcess(created.Process, created.ProcessId, earlier);
    }

    public void Dispose()
    {
        if (taskbar != null)
        {
            PostThreadMessage(taskbarThread, Quit, IntPtr.Zero, IntPtr.Zero);
            taskbar.Join(2000);
        }
        CloseDesktop(desktop);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size;
        public uint Style;
        public IntPtr Procedure;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public IntPtr Wide;
        public IntPtr Parameter;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInformation
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int CharactersX;
        public int CharactersY;
        public int Fill;
        public int Flags;
        public short Show;
        public short ReservedSize;
        public IntPtr ReservedData;
        public IntPtr Input;
        public IntPtr Output;
        public IntPtr Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDesktop(string name, string? device, IntPtr mode, int flags, uint access, IntPtr security);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WindowClass description);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int extended, string className, string title, int style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wide, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Message message, IntPtr window, uint first, uint last);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(int thread, uint message, IntPtr wide, IntPtr parameter);

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity,
        IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string? directory,
        ref StartupInformation startup, out ProcessInformation created);
}
