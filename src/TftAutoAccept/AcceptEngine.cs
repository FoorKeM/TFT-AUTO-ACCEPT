using System;
using System.Collections.Generic;
using System.Threading;

namespace TftAutoAccept;

internal enum Tone
{
    Muted,
    Normal,
    Good,
    Sent,
    Warning,
    Error,
}

/// <summary>Estado que el trabajador comunica a la ventana.</summary>
internal sealed class StatusMessage
{
    public StatusMessage(int generation, string text, Tone tone, bool fatal = false)
    {
        Generation = generation;
        Text = text;
        Tone = tone;
        Fatal = fatal;
    }

    public int Generation { get; }

    public string Text { get; }

    public Tone Tone { get; }

    /// <summary>El trabajador detuvo la activación.</summary>
    public bool Fatal { get; }

    public bool SameAs(StatusMessage? other) =>
        other != null && Generation == other.Generation && Text == other.Text
        && Tone == other.Tone && Fatal == other.Fatal;
}

internal static class Messages
{
    public const string Disabled = "Desactivado";
    public const string Enabled = "Activado. Analizando...";
    public const string Searching = "Buscando el cliente...";
    public const string Found = "¡Partida encontrada! Aceptando en 1 segundo...";
    public const string Accepted = "¡Aceptada! Esperando jugadores...";
    public const string Sent = "Aceptación enviada. Esperando confirmación...";
    // El modal de TFT no cambia si se acepta por API.
    public const string ServerConfirmed = "Aceptada. Confirmado por el servidor.\nEl contador de TFT puede seguir.";
    public const string Requeued = "Otro jugador no aceptó. Buscando de nuevo...";
    public const string Paused = "En partida. Autoaceptación en pausa.";
    public const string AcceptedPaused = "Partida aceptada. Autoaceptación en pausa.";
    public const string PauseUnavailable = "En partida. Pausa no disponible; consulta mínima.";
    public const string Resuming = "Partida cerrada. Reanudando...";
    public const string Expired = "La confirmación ya no está disponible.";
    public const string Declined = "Confirmación rechazada. Esperando...";
    public const string Checking = "Sin respuesta. Comprobando si ya aceptaste...";
    public const string AcceptFailed = "No se pudo confirmar la aceptación. Revisa el cliente.";
    public const string Internal = "Error interno. Autoaceptación detenida.";

    /// <summary>Texto, tono y segundos hasta la siguiente consulta.</summary>
    public static (string Text, Tone Tone, double Interval) ForPhase(Phase phase) => phase switch
    {
        Phase.Lobby => ("Esperando en la sala...", Tone.Normal, 1.0),
        // En cola se revisa cada medio segundo para detectar antes la partida.
        Phase.Matchmaking => ("Buscando partida en cola...", Tone.Good, AcceptEngine.ReadyInterval),
        Phase.InProgress => ("En partida...", Tone.Muted, 10.0),
        Phase.EndOfGame => ("Partida finalizada", Tone.Muted, 1.0),
        _ => ("Cliente conectado. Esperando...", Tone.Muted, 1.0),
    };

    public static string ForError(ErrorKind kind) => kind switch
    {
        ErrorKind.Connection => "Sin conexión con el cliente. Reintentando...",
        ErrorKind.Timeout => "El cliente tardó demasiado en responder.",
        ErrorKind.Auth => "Credenciales vencidas. Buscando el cliente...",
        ErrorKind.Http => "El cliente devolvió un error HTTP.",
        ErrorKind.Data => "El cliente devolvió datos no válidos.",
        ErrorKind.Discovery => "No se pudo consultar el proceso del cliente.",
        ErrorKind.Log => "No se puede leer el registro del nuevo TFT.",
        ErrorKind.Unconfirmed => "Respuesta de aceptación incierta. Revisa TFT; no se reintentará.",
        _ => "No se pudo completar la operación.",
    };
}

/// <summary>Una pulsación de Activar. Desactivar la cancela para siempre.</summary>
internal sealed class Activation
{
    public Activation(int generation, ICancelSignal cancelled)
    {
        Generation = generation;
        Cancelled = cancelled;
    }

    public int Generation { get; }

    public ICancelSignal Cancelled { get; }

    /// <summary>Espera nativa en curso. Solo se usa bajo el bloqueo del motor.</summary>
    public IPauseWait? Pause { get; set; }
}

/// <summary>
/// Trabajador que detecta la confirmación, espera un segundo y la acepta una
/// sola vez. No conoce la ventana: comunica su estado con StatusChanged, que
/// se invoca desde el hilo del trabajador.
/// </summary>
internal sealed class AcceptEngine
{
    public const double ReadyInterval = 0.5;
    public const double DefaultInterval = 1.0;
    public const double MaxReconnectInterval = 15.0;
    public const double AcceptDelay = 1.0;
    public const double RetryDelay = 1.0;
    public const int MaxAcceptAttempts = 2;

    /// <summary>Estado de la confirmación de partida vigente.</summary>
    internal sealed class Confirmation
    {
        public bool Active;
        public double? LastTimer;
        public ReadyResponse LastResponse;
        public double? Deadline;
        public double? RetryAt;
        public bool Accepted;
        public bool Sent; // Enviada por el programa.
        public bool ServerConfirmed;
        public int Attempts;
        public string? Failure;
    }

    private readonly object gate = new();
    private readonly Func<IGameClient> createClient;
    private readonly Func<double> clock;
    private readonly Func<ICancelSignal> createSignal;
    private Thread? worker;
    private bool stopping;
    private int generation;
    private Activation? activation;
    private StatusMessage? lastEmitted;
    private bool pauseUnavailable;

    public AcceptEngine(Func<IGameClient>? createClient = null, Func<double>? clock = null,
        Func<ICancelSignal>? createSignal = null)
    {
        this.createClient = createClient ?? (() => new StandaloneTftClient());
        this.clock = clock ?? Clock.Monotonic;
        this.createSignal = createSignal ?? (() => new CancelSignal());
    }

    public event Action<StatusMessage>? StatusChanged;

    /// <summary>Confirmación vigente; visible para las pruebas.</summary>
    internal Confirmation Current { get; private set; } = new();

    /// <summary>Aceptación enviada sin confirmar.</summary>
    internal bool UnconfirmedSend { get; private set; }

    /// <summary>El servidor volvió a la cola después de aceptar.</summary>
    internal bool Requeued { get; private set; }

    public Activation? Activation
    {
        get
        {
            lock (gate)
                return activation;
        }
    }

    public bool IsActive => Activation is { Cancelled.IsSet: false };

    public bool WorkerAlive => worker is { IsAlive: true };

    public void Start()
    {
        worker = new Thread(Work) { Name = "auto-accept" };
        worker.Start();
    }

    public Activation? Activate()
    {
        lock (gate)
        {
            if (stopping)
                return null;
            Cancel();
            activation = new Activation(++generation, createSignal());
            Monitor.PulseAll(gate);
            return activation;
        }
    }

    public void Deactivate()
    {
        lock (gate)
        {
            Cancel();
            activation = null;
            Monitor.PulseAll(gate);
        }
    }

    /// <summary>Cancela todo y pide al trabajador que termine.</summary>
    public void Stop()
    {
        lock (gate)
        {
            stopping = true;
            Deactivate();
        }
    }

    /// <summary>Espera el fin del trabajador. Devuelve false si no terminó en el plazo.</summary>
    public bool Join(TimeSpan timeout) => worker == null || worker.Join(timeout);

    /// <summary>El mensaje pertenece a la activación vigente; los anteriores se descartan.</summary>
    public bool IsCurrent(StatusMessage message) =>
        Activation is { } active && active.Generation == message.Generation
        && (message.Fatal || !active.Cancelled.IsSet);

    private void Cancel()
    {
        // Bajo el bloqueo: el trabajador no cierra la espera mientras otro
        // hilo la está cancelando.
        if (activation == null)
            return;
        activation.Cancelled.Set();
        activation.Pause?.Cancel();
    }

    private void Work()
    {
        IGameClient? client = null;
        try
        {
            while (NextActivation() is { } next)
            {
                try
                {
                    client ??= createClient();
                    try
                    {
                        Run(client, next);
                    }
                    finally
                    {
                        client.Disconnect();
                    }
                }
                catch (Exception error)
                {
                    // Barrera final: una excepción desconocida podría contener
                    // secretos en su mensaje, por eso solo se registra su tipo.
                    Log.Error("Trabajador detenido: " + error.GetType().Name);
                    next.Cancelled.Set();
                    Emit(next, Messages.Internal, Tone.Error, fatal: true);
                }
            }
        }
        finally
        {
            client?.Close();
        }
    }

    /// <summary>Duerme sin consumo hasta que haya una activación. Null al salir.</summary>
    private Activation? NextActivation()
    {
        lock (gate)
        {
            while (!stopping && activation is not { Cancelled.IsSet: false })
                Monitor.Wait(gate);
            return stopping ? null : activation;
        }
    }

    private void Emit(Activation source, string text, Tone tone, bool fatal = false)
    {
        var message = new StatusMessage(source.Generation, text, tone, fatal);
        if ((!fatal && source.Cancelled.IsSet) || message.SameAs(lastEmitted))
            return;
        lastEmitted = message;
        StatusChanged?.Invoke(message);
    }

    private void EmitError(Activation source, ClientException error)
    {
        string text = Messages.ForError(error.Kind);
        if (error.Status != null)
            text += $" (HTTP {error.Status})";
        if (!source.Cancelled.IsSet && !new StatusMessage(source.Generation, text, Tone.Error).SameAs(lastEmitted))
            Log.Warning("Cliente: " + error.Message);
        Emit(source, text, Tone.Error);
    }

    /// <summary>Atiende una activación hasta que se cancele. Público para las pruebas.</summary>
    internal void Run(IGameClient client, Activation source)
    {
        ICancelSignal cancelled = source.Cancelled;
        double reconnect = 1.0;
        // Una activación inicia su espera; conserva resultados de envíos previos.
        Current.Deadline = null;
        UnconfirmedSend = Requeued = false;
        bool checkGame = true;
        while (!cancelled.IsSet)
        {
            double interval;
            try
            {
                // Al activar también detecta una partida que ya estaba abierta.
                // Tras cada cierre vuelve a comprobar por si hubo un reinicio.
                if (checkGame)
                {
                    if (PauseForGame(client, source))
                        continue;
                    checkGame = false;
                }
                if (!client.Connected)
                {
                    if (lastEmitted?.Generation != source.Generation)
                        Emit(source, Messages.Searching, Tone.Warning);
                    if (!client.Connect(cancelled))
                    {
                        checkGame = true;
                        string pending = client.PendingMessage;
                        Emit(source, pending.Length > 0 ? pending : Messages.Searching, Tone.Warning);
                        if (client.FastReconnect)
                        {
                            // Con TFT abierto, recuperar en un segundo sin
                            // despertar por cada escritura masiva del registro.
                            cancelled.Wait(DefaultInterval);
                            reconnect = 1.0;
                        }
                        else
                        {
                            WaitForClient(client, source, reconnect);
                            reconnect = Math.Min(reconnect * 2, MaxReconnectInterval);
                        }
                        continue;
                    }
                }
                Phase phase = client.GetPhase(cancelled);
                if (cancelled.IsSet)
                    break;
                if (phase == Phase.InProgress)
                {
                    checkGame = true;
                    if (PauseForGame(client, source))
                        continue;
                    checkGame = false;
                }
                interval = phase == Phase.ReadyCheck
                    ? ReadyStep(client, source)
                    : IdleStep(client, source, phase);
                reconnect = 1.0;
            }
            catch (ClientException error) when (error.Kind == ErrorKind.Cancelled)
            {
                break;
            }
            catch (ClientException error)
            {
                checkGame = true;
                EmitError(source, error);
                if (error.Kind is ErrorKind.Auth or ErrorKind.Connection)
                    client.Disconnect();
                bool fast = client.FastReconnect;
                interval = fast ? DefaultInterval : reconnect;
                reconnect = fast ? 1.0 : Math.Min(reconnect * 2, MaxReconnectInterval);
            }
            cancelled.Wait(interval);
        }
    }

    private double IdleStep(IGameClient client, Activation source, Phase phase)
    {
        Current = new Confirmation();
        if (phase != Phase.Matchmaking)
        {
            UnconfirmedSend = Requeued = false;
        }
        else if (UnconfirmedSend)
        {
            // Se aceptó y el servidor volvió a la cola: falló otro jugador.
            UnconfirmedSend = false;
            Requeued = client.AcceptConfirmed() != true;
            if (Requeued)
                Log.Info("Vuelta a la cola tras aceptar");
        }
        (string text, Tone tone, double interval) = Messages.ForPhase(phase);
        if (Requeued)
            (text, tone) = (Messages.Requeued, Tone.Warning);
        if (phase == Phase.InProgress && pauseUnavailable)
            (text, tone) = (Messages.PauseUnavailable, Tone.Warning);
        Emit(source, text, tone);
        return interval;
    }

    private void Observe(ReadyCheck? ready)
    {
        if (ready == null)
        {
            Current = new Confirmation();
            return;
        }
        // Timer son los segundos desde el aviso: si baja, es un aviso nuevo.
        bool restarted = ready.Timer < Current.LastTimer - 0.25;
        bool responseReset = Current.LastResponse != ReadyResponse.None && ready.Response == ReadyResponse.None;
        if (!Current.Active || restarted || responseReset)
            Current = new Confirmation { Active = true };
        Current.LastTimer = ready.Timer;
        Current.LastResponse = ready.Response;
        if (ready.Response == ReadyResponse.Accepted)
            Current.Accepted = true;
    }

    private double ReadyStep(IGameClient client, Activation source)
    {
        Requeued = false;
        ICancelSignal cancelled = source.Cancelled;
        ReadyCheck? ready = client.GetReadyCheck(cancelled);
        if (cancelled.IsSet)
            return ReadyInterval;
        Observe(ready);
        Confirmation current = Current;
        if (ready == null)
        {
            Emit(source, Messages.Expired, Tone.Muted);
            return ReadyInterval;
        }
        if (current.Accepted)
        {
            EmitAccepted(client, source, current);
            return ReadyInterval;
        }
        if (ready.Response == ReadyResponse.Declined)
        {
            current.Deadline = null;
            Emit(source, Messages.Declined, Tone.Muted);
            return ReadyInterval;
        }
        if (current.Failure != null)
        {
            Emit(source, current.Failure, Tone.Error);
            return ReadyInterval;
        }
        double now = clock();
        if (current.Deadline == null)
        {
            current.Deadline = now + AcceptDelay;
            Emit(source, Messages.Found, Tone.Warning);
        }
        double due = current.RetryAt ?? current.Deadline.Value;
        if (now < due)
            return Math.Min(ReadyInterval, due - now);
        // Revalidar después del retraso; nunca aceptar usando la fase antigua.
        if (client.GetPhase(cancelled) != Phase.ReadyCheck)
        {
            Current = new Confirmation();
            return ReadyInterval;
        }
        ReadyCheck? latest = client.GetReadyCheck(cancelled);
        if (cancelled.IsSet)
            return ReadyInterval;
        Observe(latest);
        if (Current != current || latest is not { Pending: true })
            return ReadyInterval;
        Send(client, source, current);
        return ReadyInterval;
    }

    private void Send(IGameClient client, Activation source, Confirmation current)
    {
        current.Attempts++;
        try
        {
            client.Accept(source.Cancelled);
        }
        catch (ClientException error)
        {
            if (error.Kind == ErrorKind.Cancelled)
                return;
            Log.Warning("Aceptación: " + error.Message);
            if (error.Kind == ErrorKind.Timeout && current.Attempts < MaxAcceptAttempts)
            {
                // Cada vuelta vuelve a comprobar la confirmación antes de reintentar.
                current.RetryAt = clock() + RetryDelay;
                Emit(source, Messages.Checking, Tone.Warning);
                return;
            }
            current.Failure = error.Kind == ErrorKind.Unconfirmed
                ? Messages.ForError(error.Kind)
                : Messages.AcceptFailed;
            Emit(source, current.Failure, Tone.Error);
            if (error.Kind is ErrorKind.Auth or ErrorKind.Connection)
                client.Disconnect();
            return;
        }
        current.Accepted = current.Sent = true;
        UnconfirmedSend = true;
        Log.Info("Aceptación enviada correctamente");
        EmitAccepted(client, source, current);
    }

    private void EmitAccepted(IGameClient client, Activation source, Confirmation current)
    {
        bool? confirmed = current.Sent ? client.AcceptConfirmed() : null;
        if (confirmed == true)
        {
            UnconfirmedSend = false;
            MarkConfirmed(current);
            Emit(source, Messages.ServerConfirmed, Tone.Good);
        }
        else if (confirmed == false)
        {
            Emit(source, Messages.Sent, Tone.Sent);
        }
        else
        {
            Emit(source, Messages.Accepted, Tone.Good);
        }
    }

    private static void MarkConfirmed(Confirmation current)
    {
        if (current.ServerConfirmed)
            return;
        current.ServerConfirmed = true;
        Log.Info("Aceptación confirmada por el servidor");
    }

    /// <summary>Registra la espera para poder cancelarla. False si ya se desactivó.</summary>
    private bool Register(Activation source, IPauseWait wait)
    {
        lock (gate)
        {
            if (source.Cancelled.IsSet)
                return false;
            source.Pause = wait;
            return true;
        }
    }

    private void Release(Activation source, IPauseWait? wait)
    {
        if (wait == null)
            return;
        lock (gate)
        {
            source.Pause = null;
            wait.Close();
        }
    }

    /// <summary>Espera el fin de la partida sin consultas. False si no hay partida o no se puede esperar.</summary>
    private bool PauseForGame(IGameClient client, Activation source)
    {
        IPauseWait? wait = null;
        try
        {
            wait = client.PauseWait();
            pauseUnavailable = false;
            if (wait == null)
                return false;
            if (!Register(source, wait))
                return true;
            Confirmation current = Current;
            bool accepted = current.Sent && (current.ServerConfirmed || client.AcceptConfirmed() == true);
            if (accepted)
                MarkConfirmed(current);
            Current = new Confirmation();
            UnconfirmedSend = Requeued = false;
            client.Disconnect(); // Libera conexiones; al volver valida credenciales.
            Emit(source, accepted ? Messages.AcceptedPaused : Messages.Paused, accepted ? Tone.Good : Tone.Muted);
            Log.Info("Partida detectada; consultas en pausa");
            wait.Wait();
            if (!source.Cancelled.IsSet)
            {
                Emit(source, Messages.Resuming, Tone.Normal);
                Log.Info("Partida terminada; reanudando consultas");
            }
            return true;
        }
        catch (Exception error) when (SystemErrors.Matches(error))
        {
            // Si Windows no permite observar el proceso, conservar la consulta
            // de fase como alternativa; nunca quedar bloqueado sin poder volver.
            if (!pauseUnavailable)
                Log.Warning("Pausa nativa no disponible: " + error.GetType().Name);
            pauseUnavailable = true;
            return false;
        }
        finally
        {
            Release(source, wait);
        }
    }

    /// <summary>Espera cambios del cliente ausente, con cancelación y plazo creciente.</summary>
    private void WaitForClient(IGameClient client, Activation source, double seconds)
    {
        IPauseWait? wait = null;
        try
        {
            wait = client.ClientWait(seconds);
            if (wait == null)
                source.Cancelled.Wait(seconds);
            else if (Register(source, wait))
                wait.Wait();
        }
        catch (Exception error) when (SystemErrors.Matches(error))
        {
            source.Cancelled.Wait(seconds);
        }
        finally
        {
            Release(source, wait);
        }
    }
}
