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
        var engine = new AcceptEngine();
        using (var form = new MainForm(engine))
        {
            if (!logging)
                form.Display("Desactivado. No se pudo abrir el registro local.", Tone.Warning);
            instance.Listen(() => form.Post(form.ShowWindow));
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
