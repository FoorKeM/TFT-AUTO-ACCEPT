using System;
using System.IO;

namespace TftAutoAccept;

/// <summary>Cliente de TFT: registro incremental y autorización del Riot Client.</summary>
internal sealed class StandaloneTftClient : IGameClient
{
    public const string Executable = "TFTClient-Win64-Shipping.exe";

    public delegate IBackend BackendFactory(string host, string subject,
        Func<ICancelSignal, string> tokenProvider, Func<Membership?> membershipProvider);

    private readonly TftLog log;
    private readonly Func<int?> findProcess;
    private readonly IAuthProvider auth;
    private readonly BackendFactory createBackend;
    private readonly Func<string, int?, IChangeWait> createWait;

    private int? processId;
    private (int, double)? acceptedId;
    private IBackend? backend;

    public StandaloneTftClient(TftLog? log = null, Func<int?>? findProcess = null,
        IAuthProvider? auth = null, BackendFactory? createBackend = null,
        Func<string, int?, IChangeWait>? createWait = null)
    {
        this.log = log ?? new TftLog(Folders.TftLog);
        this.findProcess = findProcess ?? (() => Native.FindProcess(Executable));
        this.auth = auth ?? new RiotClientAuth();
        this.createBackend = createBackend
            ?? ((host, subject, token, membership) => new TftBackendClient(host, subject, token, membership));
        this.createWait = createWait ?? ((directory, process) => new DirectoryWait(directory, process));
    }

    /// <summary>Cliente de diagnóstico: no puede crear autorizaciones.</summary>
    public static StandaloneTftClient ReadOnly() => new(auth: new RiotClientAuth(allowAuthorization: false));

    public bool Connected { get; private set; }

    public string PendingMessage { get; private set; } = "Esperando el cliente de TFT...";

    /// <summary>Estado de la conexión para el diagnóstico: launcher, server o connected.</summary>
    public string? PendingReason { get; private set; }

    /// <summary>Confirmación para la que ya se intentó un envío.</summary>
    public (int, double)? AttemptedId { get; private set; }

    public bool AuthConnected => auth.Connected;

    public bool BackendReady => backend != null;

    public Phase CurrentPhase => log.Phase;

    public bool FastReconnect
    {
        get
        {
            try
            {
                return findProcess() != null;
            }
            catch (Exception error) when (SystemErrors.Matches(error))
            {
                return false;
            }
        }
    }

    public bool Connect(ICancelSignal cancelled)
    {
        cancelled.Check();
        int? current = CurrentProcess();
        if (current == null)
        {
            Disconnect();
            PendingMessage = "Esperando el cliente de TFT...";
            return false;
        }
        if (current != processId)
            StartProcess(current.Value);
        Poll(cancelled);
        if (log.Phase == Phase.InProgress)
        {
            Connected = true; // Pausar sin abrir autenticación ni HTTP durante la partida.
            return true;
        }
        if (!auth.Connected && !auth.Connect(cancelled))
            return Waiting("launcher", "Esperando la conexión con Riot Client...");
        string subject = auth.Subject ?? throw new ClientException(ErrorKind.Auth);
        // El juego anota su propia cuenta al recibir el estado de su sala.
        if (log.Membership is { } own && own.Subject != subject)
            throw new ClientException(ErrorKind.Auth);
        if (backend == null)
        {
            string? server = auth.GetServer(cancelled);
            if (server == null)
                return Waiting("server", "Esperando el servidor de TFT en Riot Client...");
            backend = createBackend(server, subject, auth.GetToken, () => log.Membership);
        }
        try
        {
            backend.ReadPlayer(cancelled);
        }
        catch (ClientException)
        {
            CloseBackend();
            throw;
        }
        cancelled.Check();
        Connected = true;
        PendingReason = "connected";
        Log.Info("Conexión interna de TFT lista");
        return true;
    }

    public Phase GetPhase(ICancelSignal cancelled)
    {
        Refresh(cancelled);
        return log.Phase;
    }

    public ReadyCheck? GetReadyCheck(ICancelSignal cancelled)
    {
        Refresh(cancelled);
        return log.Ready();
    }

    public void Accept(ICancelSignal cancelled)
    {
        Refresh(cancelled);
        (int, double)? expected = log.CheckId;
        if (!StillPending(expected, cancelled))
            throw new ClientException(ErrorKind.Cancelled);
        if (expected == acceptedId)
            return;
        if (expected == AttemptedId)
            throw new ClientException(ErrorKind.Unconfirmed);
        if (backend == null)
            throw new ClientException(ErrorKind.Connection);
        try
        {
            backend.Accept(cancelled, () =>
            {
                if (!StillPending(expected, cancelled))
                    return false;
                // El registro nativo no confirma un POST externo. Desde este
                // punto no repetir aunque falle la conexión o se desactive
                // mientras llega.
                AttemptedId = expected;
                return true;
            });
        }
        catch (ClientException error) when (error.Kind == ErrorKind.Timeout && AttemptedId == expected)
        {
            throw new ClientException(ErrorKind.Unconfirmed);
        }
        acceptedId = expected;
        cancelled.Check();
    }

    public bool? AcceptConfirmed() => acceptedId != null && log.ServerConfirmedId == acceptedId;

    public IPauseWait? PauseWait() =>
        log.Phase == Phase.InProgress && processId != null
            ? new GameWait(log, createWait(Path.GetDirectoryName(log.FilePath)!, processId))
            : null;

    public IPauseWait? ClientWait(double seconds)
    {
        string directory = Path.GetDirectoryName(log.FilePath)!;
        return Directory.Exists(directory) ? new ClientStartWait(createWait(directory, null), seconds) : null;
    }

    public void Disconnect()
    {
        Connected = false;
        CloseBackend();
        auth.Disconnect();
    }

    public void Close() => Disconnect();

    private void CloseBackend()
    {
        backend?.Close();
        backend = null;
    }

    private int? CurrentProcess()
    {
        try
        {
            return findProcess();
        }
        catch (Exception error) when (SystemErrors.Matches(error))
        {
            throw new ClientException(ErrorKind.Discovery);
        }
    }

    private void StartProcess(int current)
    {
        Disconnect();
        if (processId != null)
            log.Reset();
        processId = current;
        acceptedId = AttemptedId = null;
        PendingReason = null;
    }

    private void Poll(ICancelSignal cancelled)
    {
        cancelled.Check();
        try
        {
            log.Poll(cancelled);
        }
        catch (Exception error) when (SystemErrors.Matches(error))
        {
            throw new ClientException(ErrorKind.Log);
        }
        cancelled.Check();
    }

    private bool Waiting(string reason, string message)
    {
        PendingMessage = message;
        if (PendingReason != reason)
        {
            PendingReason = reason;
            Log.Info("Conexión TFT pendiente: " + reason);
        }
        return false;
    }

    private void Refresh(ICancelSignal cancelled)
    {
        cancelled.Check();
        if (processId == null || CurrentProcess() != processId)
        {
            Disconnect();
            throw new ClientException(ErrorKind.Connection);
        }
        Poll(cancelled);
        if (log.Phase == Phase.InProgress)
            return;
        if (backend == null || !Connected)
        {
            Connected = false;
            throw new ClientException(ErrorKind.Connection);
        }
    }

    private bool StillPending((int, double)? expected, ICancelSignal cancelled)
    {
        cancelled.Check();
        if (CurrentProcess() != processId)
            throw new ClientException(ErrorKind.Cancelled);
        Poll(cancelled);
        return expected != null && log.Phase == Phase.ReadyCheck && log.CheckId == expected
            && log.Ready() is { Pending: true };
    }
}
