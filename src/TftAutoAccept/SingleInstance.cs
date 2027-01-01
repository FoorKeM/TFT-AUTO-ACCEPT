using System;
using System.Threading;

namespace TftAutoAccept;

/// <summary>
/// Una sola copia por sesión de Windows. Abrir otra muestra la ventana de la
/// primera, también si estaba oculta en la bandeja.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private const int ClosingMilliseconds = 500;

    private readonly Mutex mutex;
    private readonly EventWaitHandle show;
    private RegisteredWaitHandle? registration;

    private SingleInstance(Mutex mutex, EventWaitHandle show)
    {
        this.mutex = mutex;
        this.show = show;
    }

    /// <summary>Devuelve null si ya había otra copia, a la que pide mostrarse.</summary>
    public static SingleInstance? Acquire(string name)
    {
        EventWaitHandle show;
        Mutex mutex;
        try
        {
            show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + name + "-show");
            mutex = new Mutex(false, @"Local\" + name);
        }
        catch (UnauthorizedAccessException)
        {
            return null; // La otra copia se abrió como administrador.
        }
        if (!Take(mutex, 0))
        {
            Native.AllowForeground();
            show.Set();
            // La otra copia puede estar terminando: darle un momento.
            if (!Take(mutex, ClosingMilliseconds))
            {
                mutex.Dispose();
                show.Dispose();
                return null;
            }
            show.Reset();
        }
        return new SingleInstance(mutex, show);
    }

    private static bool Take(Mutex mutex, int milliseconds)
    {
        try
        {
            return mutex.WaitOne(milliseconds);
        }
        catch (AbandonedMutexException)
        {
            return true; // La copia anterior terminó sin liberarlo.
        }
    }

    /// <summary>Invoca la acción, en otro hilo, cada vez que se abre otra copia.</summary>
    public void Listen(Action requested) => registration = ThreadPool.RegisterWaitForSingleObject(
        show, (_, _) => requested(), null, Timeout.Infinite, executeOnlyOnce: false);

    /// <summary>Llamar desde el mismo hilo que Acquire.</summary>
    public void Dispose()
    {
        registration?.Unregister(null);
        mutex.ReleaseMutex();
        mutex.Dispose();
        show.Dispose();
    }
}
