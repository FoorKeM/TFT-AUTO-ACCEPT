using System;
using System.Windows.Forms;

namespace TftAutoAccept;

internal static class Program
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    [STAThread]
    private static int Main(string[] arguments)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // Las excepciones pueden contener datos sensibles: registrar solo su tipo.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, failure) => Log.Error("Ventana: " + failure.Exception.GetType().Name);
        if (arguments.Length >= 2 && arguments[0].StartsWith("--check-", StringComparison.Ordinal))
            return Diagnostics.Run(arguments);

        using SingleInstance? instance = SingleInstance.Acquire("TFT-AUTO-ACCEPT");
        if (instance == null)
            return 0;
        bool logging = true;
        try
        {
            Log.Open(Folders.OwnLogs);
        }
        catch (Exception error) when (SystemErrors.Matches(error))
        {
            logging = false;
        }
        return Run(new AcceptEngine(), () => Native.FindProcess(StandaloneTftClient.Executable), GameExit.RestartMargin, form =>
        {
            if (!logging)
                form.Display("Desactivado. No se pudo abrir el registro local.", Tone.Warning);
            instance.Listen(() => form.Post(form.ShowWindow));
        });
    }

    /// <summary>Muestra la ventana y atiende hasta Salir o hasta que TFT se cierre.</summary>
    internal static int Run(AcceptEngine engine, Func<int?> findGame, TimeSpan restartMargin, Action<MainForm> prepare)
    {
        using (var form = new MainForm(engine))
        using (var game = new GameExit(findGame, restartMargin, () => form.Post(form.Exit)))
        {
            prepare(form);
            // Cada cambio de estado permite detectar un TFT abierto más tarde.
            engine.StatusChanged += _ => game.Watch();
            game.Watch();
            engine.Start();
            try
            {
                Application.Run(form);
            }
            finally
            {
                engine.Stop();
            }
        }
        return Finish(engine);
    }

    /// <summary>Espera al trabajador. Si no responde, termina solo este proceso.</summary>
    internal static int Finish(AcceptEngine engine)
    {
        if (engine.Join(ShutdownTimeout))
            return 0;
        Log.Error("Cierre forzado: un hilo no terminó dentro del plazo");
        Environment.Exit(1);
        return 1;
    }
}
