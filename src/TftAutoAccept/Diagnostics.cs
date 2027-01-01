using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TftAutoAccept;

/// <summary>
/// Comprobaciones del EXE final. Nunca aceptan partidas reales y su informe
/// solo incluye estados: ni tokens, ni identificadores, ni mensajes de error.
///
///   --check-ui informe.json
///   --check-error informe.json
///   --check-runtime informe.json caso
///   --check-connection informe.json
///   --check-hang informe.json
///   --check-game-exit informe.json pid [hide]
/// </summary>
internal static class Diagnostics
{
    public static readonly string[] RuntimeCases =
    {
        "disabled_window", "disabled_tray", "queue", "game", "game_resume", "exit_during_read", "exit_during_post",
    };

    public static int Run(string[] arguments)
    {
        var report = new Report();
        try
        {
            switch (arguments[0])
            {
                case "--check-ui":
                    CheckUi(report, Path.ChangeExtension(arguments[1], null));
                    break;
                case "--check-error":
                    CheckFatalError(report);
                    break;
                case "--check-runtime" when arguments.Length == 3:
                    CheckRuntime(report, arguments[2]);
                    break;
                case "--check-connection":
                    CheckConnection(report, StandaloneTftClient.ReadOnly(), 5);
                    break;
                case "--check-game-exit" when arguments.Length >= 3:
                    return CheckGameExit(int.Parse(arguments[2], CultureInfo.InvariantCulture), arguments.Length > 3);
                case "--check-hang":
                    return CheckHang();
                default:
                    return 2;
            }
        }
        catch (CheckFailedException failure)
        {
            report["ok"] = false;
            report["failed"] = failure.Message;
        }
        catch (Exception error)
        {
            report["ok"] = false;
            report["error"] = error.GetType().Name;
        }
        File.WriteAllText(arguments[1], report.ToString(), new UTF8Encoding(false));
        return report["ok"] is true ? 0 : 1;
    }

    private sealed class CheckFailedException : Exception
    {
        public CheckFailedException(string message) : base(message)
        {
        }
    }

    internal sealed class Report
    {
        private readonly List<KeyValuePair<string, object?>> values = new();

        public object? this[string key]
        {
            get => values.FirstOrDefault(item => item.Key == key).Value;
            set
            {
                int index = values.FindIndex(item => item.Key == key);
                var item = new KeyValuePair<string, object?>(key, value);
                if (index < 0)
                    values.Add(item);
                else
                    values[index] = item;
            }
        }

        public override string ToString() =>
            "{\n" + string.Join(",\n", values.Select(item => $"  {Write(item.Key)}: {Write(item.Value)}")) + "\n}\n";

        private static string Write(object? value) => value switch
        {
            null => "null",
            bool flag => flag ? "true" : "false",
            string text => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
            IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Select(Write)) + "]",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => throw new ArgumentException("Tipo no admitido"),
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new CheckFailedException(message);
    }

    /// <summary>Atiende la ventana hasta cumplir la condición o agotar el plazo.</summary>
    private static bool Pump(Func<bool> condition, double seconds)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed.TotalSeconds >= seconds)
                return false;
            Application.DoEvents();
            Thread.Sleep(10);
        }
        return true;
    }

    /// <summary>Conexión real de solo lectura; no crea autorizaciones ni aceptaciones.</summary>
    internal static void CheckConnection(Report report, StandaloneTftClient client, double seconds)
    {
        var signal = new CancelSignal();
        var errors = new List<string>();
        var watch = Stopwatch.StartNew();
        report["ok"] = false;
        try
        {
            do
            {
                try
                {
                    bool connected = client.Connect(signal);
                    report["auth_connected"] = client.AuthConnected;
                    report["backend_ready"] = client.BackendReady;
                    report["pending_reason"] = client.PendingReason;
                    report["phase"] = client.CurrentPhase.ToString();
                    if (connected)
                    {
                        report["phase"] = client.GetPhase(signal).ToString();
                        report["ok"] = true;
                        break;
                    }
                }
                catch (ClientException error)
                {
                    string text = error.Kind.ToString();
                    if (!errors.Contains(text))
                        errors.Add(text);
                }
            }
            while (watch.Elapsed.TotalSeconds < seconds && !signal.Wait(0.2));
            report["connect_seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 3);
        }
        finally
        {
            report["errors"] = errors;
            client.Close();
        }
    }

    /// <summary>Ventana, pregunta de cierre y bandeja reales, sin trabajador ni red.</summary>
    private static void CheckUi(Report report, string images)
    {
        void Save(Control control, string name)
        {
            using var bitmap = new Bitmap(control.Width, control.Height);
            control.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save($"{images}-{name}.png");
        }

        var checks = new List<string>();
        report["checks"] = checks;
        var engine = new AcceptEngine(() => throw new InvalidOperationException());
        using var form = new MainForm(engine) { Opacity = 0 };
        form.Show();
        Application.DoEvents();

        float scale;
        using (Graphics graphics = form.CreateGraphics())
            scale = graphics.DpiX / 96;
        report["scale"] = scale;
        Require(form.Text == App.Name, "Título incorrecto");
        Require(!engine.IsActive && form.StatusText == Messages.Disabled, "Debe abrir desactivado");
        Require(Math.Abs(form.ClientSize.Width - 260 * scale) < 2 && Math.Abs(form.ClientSize.Height - 160 * scale) < 2,
            "Ventana no compacta");
        Require(form.Controls.Cast<Control>().All(control => form.ClientRectangle.Contains(control.Bounds)), "Control fuera de la ventana");
        Require(form.Controls.Cast<Control>().Any(control => control.Text == "Espera: 1 segundo"), "Falta la espera fija");
        Save(form, "disabled");
        checks.Add("compact_window");

        void CloseAndChoose(Func<CloseDialog, Button> choose)
        {
            form.Post(() =>
            {
                form.Question!.Opacity = 0;
                Save(form.Question, "close");
                choose(form.Question).PerformClick();
            });
            form.Close();
        }

        CloseAndChoose(dialog => dialog.DismissButton);
        Require(form.Visible && form.Question == null, "Cancelar cerró la ventana");
        checks.Add("close_question_cancel");

        form.ToggleButton.PerformClick();
        Activation active = engine.Activation!;
        Require(engine.IsActive && form.ToggleButton.Text == "Desactivar", "No se activó");
        form.Display(Messages.ServerConfirmed, Tone.Good);
        Save(form, "active");
        bool taskbar = Native.HasTaskbar();
        report["taskbar"] = taskbar;
        CloseAndChoose(dialog => dialog.HideButton);
        Require(ReferenceEquals(engine.Activation, active) && engine.IsActive, "Ocultar cambió la activación");
        if (taskbar)
        {
            Require(!form.Visible && form.Tray!.Visible && form.TrayToggle!.Text == "Desactivar", "No se ocultó en la bandeja");
            NotifyIcon tray = form.Tray!;
            MenuItem toggle = form.TrayToggle!;
            Icon activeIcon = tray.Icon;
            toggle.PerformClick();
            Require(!engine.IsActive && active.Cancelled.IsSet && !form.Visible, "Desactivar desde la bandeja falló");
            Require(toggle.Text == "Activar" && !ReferenceEquals(tray.Icon, activeIcon), "Bandeja desincronizada");
            toggle.PerformClick();
            Require(engine.IsActive && !form.Visible && ReferenceEquals(tray.Icon, activeIcon), "Activar desde la bandeja falló");
            checks.Add("tray_toggle");
            form.TrayShow!.PerformClick();
            Require(form.Visible && form.ToggleButton.Text == "Desactivar", "Mostrar no restauró la ventana");
            form.ToggleButton.PerformClick();
            form.HideToTray();
            Require(!form.Visible && !engine.IsActive && ReferenceEquals(tray, form.Tray), "La bandeja no se reutilizó");
            form.ShowWindow();
            checks.Add("tray_restore_and_reuse");
        }
        else
        {
            Require(form.Visible && form.Tray == null, "La ventana quedó inaccesible sin barra de tareas");
            checks.Add("no_taskbar_keeps_window");
        }
        // Salir desde la bandeja con la pregunta todavía abierta.
        form.Post(() =>
        {
            form.Question!.Opacity = 0;
            form.Exit();
        });
        form.Close();
        Application.DoEvents();
        Require(!form.Visible && !engine.IsActive && form.Tray is not { Visible: true }, "Salir no terminó");
        Require(engine.Activate() == null, "Se pudo activar después de salir");
        checks.Add("exit");
        report["ok"] = true;
    }

    /// <summary>Un error interno deja la ventana y la bandeja en Desactivado.</summary>
    private static void CheckFatalError(Report report)
    {
        var engine = new AcceptEngine(() => throw new InvalidOperationException());
        using var form = new MainForm(engine) { Opacity = 0 };
        form.Show();
        if (Native.HasTaskbar())
            form.HideToTray();
        engine.Start();
        try
        {
            form.SetActive(true);
            Require(Pump(() => form.StatusText == Messages.Internal, 5), "No se mostró el error interno");
            Require(!engine.IsActive && form.ToggleButton.Text == "Activar Auto-Aceptar", "El error no desactivó la ventana");
            Require(form.TrayToggle == null || form.TrayToggle.Text == "Activar", "El error no desactivó la bandeja");
        }
        finally
        {
            engine.Stop();
        }
        form.Exit();
        Require(engine.Join(TimeSpan.FromSeconds(5)), "Trabajador residual");
        report["ok"] = true;
    }

    /// <summary>El programa completo, con un proceso de prueba en lugar de TFT. Termina al cerrarse ese proceso.</summary>
    private static int CheckGameExit(int id, bool hide)
    {
        bool Alive()
        {
            bool found = false;
            Native.VisitProcesses((process, _, _) => !(found |= process == id));
            return found;
        }
        var client = new ProbeClient(Phase.Matchmaking, null, "");
        return Program.Run(new AcceptEngine(() => client), () => Alive() ? id : null, TimeSpan.FromSeconds(1), form =>
        {
            if (hide)
                form.Post(() =>
                {
                    form.SetActive(true);
                    form.HideToTray();
                });
        });
    }

    /// <summary>Un trabajador que no responde no puede impedir la salida.</summary>
    private static int CheckHang()
    {
        var client = new ProbeClient(Phase.Matchmaking, null, "hang");
        var engine = new AcceptEngine(() => client);
        engine.Start();
        engine.Activate();
        client.Entered.Wait(5000);
        engine.Stop();
        return Program.Finish(engine);
    }

    /// <summary>Cliente simulado que cuenta consultas y aceptaciones.</summary>
    private sealed class ProbeClient : IGameClient
    {
        private readonly string slow;
        private readonly Stopwatch watch = Stopwatch.StartNew();
        private ProbePause? pause;

        public ProbeClient(Phase phase, ProbePause? pause, string slow)
        {
            Phase = phase;
            this.pause = pause;
            this.slow = slow;
        }

        public volatile Phase Phase;
        public volatile int Reads;
        public volatile int Accepts;
        public volatile bool Closed;

        public ManualResetEventSlim Entered { get; } = new(false);

        public bool Connected => true;

        public string PendingMessage => "";

        public bool FastReconnect => false;

        public bool Connect(ICancelSignal cancelled) => true;

        public Phase GetPhase(ICancelSignal cancelled)
        {
            Reads++;
            if (slow == "read")
                FinishLate();
            if (slow == "hang")
            {
                Entered.Set();
                Thread.Sleep(60_000);
            }
            return Phase;
        }

        public ReadyCheck? GetReadyCheck(ICancelSignal cancelled) => new(ReadyResponse.None, watch.Elapsed.TotalSeconds);

        public void Accept(ICancelSignal cancelled)
        {
            Accepts++;
            if (slow == "post")
                FinishLate();
        }

        /// <summary>Petición en curso que termina después de pedir la salida.</summary>
        private void FinishLate()
        {
            Entered.Set();
            Thread.Sleep(700);
        }

        public bool? AcceptConfirmed() => null;

        public IPauseWait? PauseWait() => Interlocked.Exchange(ref pause, null);

        public IPauseWait? ClientWait(double seconds) => null;

        public void Disconnect()
        {
        }

        public void Close() => Closed = true;
    }

    private sealed class ProbePause : IPauseWait
    {
        private readonly ManualResetEventSlim done = new(false);

        public ManualResetEventSlim Entered { get; } = new(false);

        public volatile bool Closed;

        public void Wait()
        {
            Entered.Set();
            done.Wait();
        }

        public void Cancel() => done.Set();

        public void Close() => Closed = true;
    }

    /// <summary>Consumo y salida con la ventana y el trabajador reales y un cliente simulado.</summary>
    private static void CheckRuntime(Report report, string name)
    {
        Require(RuntimeCases.Contains(name), "Caso desconocido");
        report["case"] = name;
        bool disabled = name.StartsWith("disabled", StringComparison.Ordinal);
        bool game = name.StartsWith("game", StringComparison.Ordinal);
        string slow = name switch { "exit_during_read" => "read", "exit_during_post" => "post", _ => "" };
        ProbePause? pause = game ? new ProbePause() : null;
        var client = new ProbeClient(game ? Phase.InProgress : slow.Length > 0 ? Phase.ReadyCheck : Phase.Matchmaking, pause, slow);
        var engine = new AcceptEngine(() => client);
        int updates = 0;
        engine.StatusChanged += _ => Interlocked.Increment(ref updates);
        using Process process = Process.GetCurrentProcess();
        using (var form = new MainForm(engine) { Opacity = 0 })
        {
            form.Show();
            Application.DoEvents();
            report["window_seconds"] = Math.Round((DateTime.Now - process.StartTime).TotalSeconds, 3);
            engine.Start();
            try
            {
                if (!disabled)
                    form.SetActive(true);
                if (name != "disabled_window" && Native.HasTaskbar())
                    form.HideToTray();
                if (slow.Length > 0)
                    Require(Pump(() => client.Entered.IsSet, 5), "No empezó la petición");
                else
                    Measure(report, process, client, () => updates, name == "game_resume" ? 1 : 8);
                if (game)
                {
                    Require(pause!.Entered.IsSet && client.Reads == 0, "Consultó durante la partida");
                    Require(engine.IsActive, "La pausa perdió la activación");
                }
                if (name == "game_resume")
                {
                    client.Phase = Phase.Matchmaking;
                    pause!.Cancel();
                    Require(Pump(() => client.Reads > 1, 3), "No reanudó las consultas");
                }
                if (disabled)
                    Require(client.Reads == 0, "Consultó desactivado");
            }
            finally
            {
                engine.Stop();
            }
            int accepts = client.Accepts;
            var exit = Stopwatch.StartNew();
            form.Exit();
            Require(engine.Join(TimeSpan.FromSeconds(5)), "Trabajador residual");
            report["exit_seconds"] = Math.Round(exit.Elapsed.TotalSeconds, 3);
            Require(client.Accepts == accepts && accepts == (slow == "post" ? 1 : 0), "Aceptación inesperada");
            Require(disabled || client.Closed, "Cliente sin cerrar");
            Require(pause == null || pause.Closed, "Pausa sin cerrar");
        }
        report["ok"] = true;
    }

    private static void Measure(Report report, Process process, ProbeClient client, Func<int> updates, double seconds)
    {
        Pump(() => false, 1); // Dejar terminar el arranque.
        // Sin Application.DoEvents: el bucle normal de Windows no sondea.
        using var loop = new ApplicationContext();
        using var timer = new System.Windows.Forms.Timer { Interval = (int)(seconds * 1000) };
        timer.Tick += (_, _) => loop.ExitThread();
        int readsBefore = client.Reads;
        int updatesBefore = updates();
        process.Refresh();
        TimeSpan cpuBefore = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        timer.Start();
        Application.Run(loop);
        process.Refresh();
        report["cpu_percent_one_core"] =
            Math.Round((process.TotalProcessorTime - cpuBefore).TotalSeconds * 100 / watch.Elapsed.TotalSeconds, 3);
        report["private_mib"] = Math.Round(process.PrivateMemorySize64 / 1048576.0, 1);
        report["working_set_mib"] = Math.Round(process.WorkingSet64 / 1048576.0, 1);
        report["threads"] = process.Threads.Count;
        report["reads"] = client.Reads - readsBefore;
        report["ui_updates"] = updates() - updatesBefore;
    }
}
