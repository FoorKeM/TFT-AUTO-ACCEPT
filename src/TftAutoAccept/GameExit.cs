using System;
using System.Threading;

namespace TftAutoAccept;

/// <summary>
/// Avisa cuando TFT se cierra después de haberlo visto abierto. Espera el fin
/// del proceso con un aviso nativo, sin sondeo, también con el bot desactivado.
/// </summary>
internal sealed class GameExit : IDisposable
{
    /// <summary>Margen para que TFT se reinicie, por ejemplo al actualizarse.</summary>
    public static readonly TimeSpan RestartMargin = TimeSpan.FromSeconds(10);

    private readonly object gate = new();
    private readonly Func<int?> findProcess;
    private readonly TimeSpan margin;
    private readonly Action closed;
    private readonly Timer timer;
    private WaitHandle? process;
    private RegisteredWaitHandle? registration;
    private bool waitingRestart;
    private bool disposed;

    /// <param name="closed">Se invoca una vez, desde otro hilo.</param>
    public GameExit(Func<int?> findProcess, TimeSpan margin, Action closed)
    {
        this.findProcess = findProcess;
        this.margin = margin;
        this.closed = closed;
        timer = new Timer(_ => Check());
    }

    /// <summary>Busca TFT si todavía no lo vigila. Se puede llamar desde cualquier hilo.</summary>
    public void Watch()
    {
        lock (gate)
        {
            if (!disposed && process == null && !waitingRestart)
                TryWatch();
        }
    }

    /// <summary>Devuelve false solo si consta que TFT no está abierto.</summary>
    private bool TryWatch()
    {
        try
        {
            if (findProcess() is not { } id)
                return false;
            process = Native.OpenProcessExit(id);
            registration = ThreadPool.RegisterWaitForSingleObject(
                process, (_, _) => Ended(), null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch (Exception error) when (SystemErrors.Matches(error))
        {
            // Ante la duda no se cierra el programa; se reintenta con el siguiente aviso.
        }
        return true;
    }

    private void Ended()
    {
        lock (gate)
        {
            if (disposed)
                return;
            Release();
            waitingRestart = true;
            timer.Change(margin, Timeout.InfiniteTimeSpan);
        }
    }

    private void Check()
    {
        lock (gate)
        {
            if (disposed)
                return;
            waitingRestart = false;
            if (TryWatch())
                return;
            disposed = true;
        }
        Log.Info("TFT se cerró; saliendo");
        closed();
    }

    private void Release()
    {
        registration?.Unregister(null);
        registration = null;
        process?.Dispose();
        process = null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Release();
            timer.Dispose();
        }
    }
}
