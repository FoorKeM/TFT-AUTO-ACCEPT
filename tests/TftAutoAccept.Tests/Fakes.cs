using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TftAutoAccept.Tests;

internal static class Sample
{
    public const string Host = "las-red.lol.sgp.pvp.net";
    public const string Subject = "00000000-0000-4000-8000-000000000001";
    public const string Party = "00000000-0000-4000-8000-000000000002";
    public const string Other = "00000000-0000-4000-8000-000000000003";

    public static readonly DateTime BaseTime = new(2026, 11, 12, 23, 0, 0, DateTimeKind.Utc);
    public static readonly double Base = Clock.ToUnix(BaseTime);

    public static string Line(string message, double seconds = 0) =>
        $"[{BaseTime.AddSeconds(seconds):yyyy.MM.dd-HH.mm.ss}:{BaseTime.AddSeconds(seconds):fff}][ 42]"
        + $"TFT: [Standalone] TFTLobbySubsystem_123: {message}";

    public static void Found(TftLog log, double seconds = 0) =>
        log.ConsumeLobby(Line("Matchmaking Update[AFK_CHECK] for PlayerId[123]", seconds));
}

internal sealed class TemporaryFolder : IDisposable
{
    public TemporaryFolder()
    {
        FullPath = Path.Combine(Path.GetTempPath(), "tft-aa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(FullPath);
    }

    public string FullPath { get; }

    public string File(string name) => Path.Combine(FullPath, name);

    public void Dispose() => Directory.Delete(FullPath, recursive: true);
}

/// <summary>Señal con reloj simulado: esperar avanza el tiempo sin dormir.</summary>
internal sealed class SimulatedSignal : ICancelSignal
{
    private readonly SimulatedClock clock;

    public SimulatedSignal(SimulatedClock clock) => this.clock = clock;

    public double StopAt { get; set; } = 20;

    public Action<double>? OnWait { get; set; }

    public List<double> Waits { get; } = new();

    public bool IsSet { get; private set; }

    public void Set() => IsSet = true;

    public bool Wait(double seconds)
    {
        Waits.Add(seconds);
        clock.Now += seconds;
        OnWait?.Invoke(clock.Now);
        if (clock.Now >= StopAt)
            Set();
        return IsSet;
    }
}

internal sealed class SimulatedClock
{
    public double Now { get; set; }
}

internal sealed class FakeClient : IGameClient
{
    private readonly SimulatedClock clock;

    public FakeClient(SimulatedClock clock)
    {
        this.clock = clock;
        PhaseSource = () => Phase.ReadyCheck;
        Ready = () => new ReadyCheck(ReadyResponse.None, clock.Now);
    }

    public Func<Phase> PhaseSource { get; set; }

    public Func<ReadyCheck?> Ready { get; set; }

    public Action AcceptEffect { get; set; } = () => { };

    public Func<bool> ConnectResult { get; set; } = () => true;

    public Func<bool?> Confirmed { get; set; } = () => null;

    public Func<IPauseWait?> Game { get; set; } = () => null;

    public Func<double, IPauseWait?> Starting { get; set; } = _ => null;

    public List<double> Accepts { get; } = new();

    public int Reads { get; private set; }

    public int Connects { get; private set; }

    public int Disconnects { get; private set; }

    public bool Closed { get; private set; }

    public bool Connected { get; set; } = true;

    public string PendingMessage => "";

    public bool FastReconnect { get; set; }

    public bool Connect(ICancelSignal cancelled)
    {
        cancelled.Check();
        Connects++;
        return Connected = ConnectResult();
    }

    public Phase GetPhase(ICancelSignal cancelled)
    {
        cancelled.Check();
        Reads++;
        return PhaseSource();
    }

    public ReadyCheck? GetReadyCheck(ICancelSignal cancelled)
    {
        cancelled.Check();
        Reads++;
        return Ready();
    }

    public void Accept(ICancelSignal cancelled)
    {
        cancelled.Check();
        Accepts.Add(clock.Now);
        AcceptEffect();
    }

    public bool? AcceptConfirmed() => Confirmed();

    public IPauseWait? PauseWait() => Game();

    public IPauseWait? ClientWait(double seconds) => Starting(seconds);

    public void Disconnect()
    {
        Connected = false;
        Disconnects++;
    }

    public void Close() => Closed = true;
}

internal sealed class FakePause : IPauseWait
{
    private readonly Action? effect;
    private readonly ManualResetEventSlim released = new(false);

    public FakePause(Action? effect = null) => this.effect = effect;

    public ManualResetEventSlim Entered { get; } = new(false);

    public bool Cancelled { get; private set; }

    public bool Closed { get; private set; }

    public void Wait()
    {
        Entered.Set();
        if (effect != null)
            effect();
        else
            released.Wait(3000);
    }

    public void Cancel()
    {
        Cancelled = true;
        released.Set();
    }

    public void Close() => Closed = true;
}

internal sealed class FakeSession : IHttpSession
{
    public readonly struct Call
    {
        public Call(string method, string url, string authorization, string? body)
        {
            Method = method;
            Url = url;
            Authorization = authorization;
            Body = body;
        }

        public string Method { get; }

        public string Url { get; }

        public string Authorization { get; }

        public string? Body { get; }
    }

    private readonly Queue<Func<HttpReply>> replies = new();

    public List<Call> Calls { get; } = new();

    /// <summary>Respuesta cuando no quedan respuestas en cola.</summary>
    public Func<Call, HttpReply> Default { get; set; } =
        _ => throw new AssertionException("Petición inesperada");

    public int Closes { get; private set; }

    public IEnumerable<string> Methods => Calls.Select(call => call.Method);

    public FakeSession Reply(int status, string body = "")
    {
        replies.Enqueue(() => new HttpReply(status, body));
        return this;
    }

    public FakeSession Fail(ErrorKind kind)
    {
        replies.Enqueue(() => throw new ClientException(kind));
        return this;
    }

    public void Clear()
    {
        replies.Clear();
        Calls.Clear();
    }

    public HttpReply Send(string method, string url, string authorization, string? json = null)
    {
        var call = new Call(method, url, authorization, json);
        Calls.Add(call);
        return replies.Count > 0 ? replies.Dequeue()() : Default(call);
    }

    public void Close() => Closes++;
}
