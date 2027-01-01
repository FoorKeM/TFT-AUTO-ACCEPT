using System;
using System.IO;
using System.Threading;

namespace TftAutoAccept;

internal enum WaitOutcome
{
    Cancelled,
    Changed,
    ProcessExited,
    TimedOut,
}

internal interface IChangeWait
{
    /// <summary>Descarta los avisos ya recibidos. Llamar antes de leer el archivo.</summary>
    void Arm();

    WaitOutcome Wait(double seconds);

    void Cancel();

    void Close();
}

/// <summary>
/// Avisos de Windows sobre una carpeta y el cierre de un proceso, sin sondeo.
/// Solo el trabajador la cierra; Cancel se sincroniza con Close mediante el
/// bloqueo de AcceptEngine.
/// </summary>
internal sealed class DirectoryWait : IChangeWait
{
    // El juego escribe muchas líneas seguidas: agruparlas evita despertar por cada una.
    private const int GroupingMilliseconds = 200;

    private readonly ManualResetEvent cancel = new(false);
    private readonly ManualResetEvent changed = new(false);
    private readonly WaitHandle? process;
    private readonly FileSystemWatcher watcher;
    private readonly WaitHandle[] handles;

    public DirectoryWait(string directory, int? processId = null)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException();
        process = processId == null ? null : Native.OpenProcessExit(processId.Value);
        handles = process == null
            ? new WaitHandle[] { cancel, changed }
            : new WaitHandle[] { cancel, changed, process };
        watcher = new FileSystemWatcher(directory)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
        };
        watcher.Changed += Notify;
        watcher.Created += Notify;
        watcher.Renamed += Notify;
        watcher.Error += Notify; // Avisos perdidos: volver a leer.
        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            Close();
            throw;
        }
    }

    public bool Closed { get; private set; }

    private void Notify(object sender, EventArgs arguments)
    {
        try
        {
            changed.Set();
        }
        catch (ObjectDisposedException)
        {
            // Aviso en curso mientras se cerraba la espera.
        }
    }

    public void Arm() => changed.Reset();

    public WaitOutcome Wait(double seconds)
    {
        switch (WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(seconds)))
        {
            case 0: return WaitOutcome.Cancelled;
            case 1: return cancel.WaitOne(GroupingMilliseconds) ? WaitOutcome.Cancelled : WaitOutcome.Changed;
            case 2: return WaitOutcome.ProcessExited;
            default: return WaitOutcome.TimedOut;
        }
    }

    public void Cancel() => cancel.Set();

    public void Close()
    {
        if (Closed)
            return;
        Closed = true;
        watcher.Dispose();
        process?.Dispose();
        changed.Dispose();
        cancel.Dispose();
    }
}

/// <summary>Espera el arranque del cliente ausente: cualquier cambio en la carpeta de su registro.</summary>
internal sealed class ClientStartWait : IPauseWait
{
    private readonly IChangeWait native;
    private readonly double seconds;

    public ClientStartWait(IChangeWait native, double seconds)
    {
        this.native = native;
        this.seconds = seconds;
    }

    public void Wait() => native.Wait(seconds);

    public void Cancel() => native.Cancel();

    public void Close() => native.Close();
}

/// <summary>Espera el fin de la partida: cambio del registro o cierre del cliente.</summary>
internal sealed class GameWait : IPauseWait
{
    public const double Recheck = 15.0;

    private readonly TftLog log;
    private readonly IChangeWait native;

    public GameWait(TftLog log, IChangeWait native)
    {
        this.log = log;
        this.native = native;
    }

    public void Wait()
    {
        bool rechecked = false;
        while (true)
        {
            // Armar ANTES de leer evita perder una transición ocurrida entre
            // la última consulta y el comienzo de la espera.
            native.Arm();
            log.Poll();
            if (log.Phase != Phase.InProgress)
            {
                if (rechecked)
                    Log.Warning("Fin de partida detectado sin aviso de Windows");
                return;
            }
            // Windows puede no avisar si el juego no vuelca su registro a disco:
            // al vencer el plazo se relee.
            switch (native.Wait(Recheck))
            {
                case WaitOutcome.Changed:
                    rechecked = false;
                    break;
                case WaitOutcome.TimedOut:
                    rechecked = true;
                    break;
                case WaitOutcome.ProcessExited:
                    log.Reset();
                    return;
                default:
                    return;
            }
        }
    }

    public void Cancel() => native.Cancel();

    public void Close() => native.Close();
}
