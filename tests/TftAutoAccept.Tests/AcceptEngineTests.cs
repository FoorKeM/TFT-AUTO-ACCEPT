using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;

namespace TftAutoAccept.Tests;

/// <summary>Motor con reloj simulado y sin hilo: cada prueba ejecuta la activación completa.</summary>
internal abstract class EngineTestBase
{
    protected readonly SimulatedClock clock = new();
    protected readonly List<StatusMessage> messages = new();
    protected FakeClient client;
    protected AcceptEngine engine;
    protected Activation activation;

    protected EngineTestBase() => (client, engine, activation) = Create();

    protected SimulatedSignal Signal => (SimulatedSignal)activation.Cancelled;

    protected IEnumerable<string> Texts => messages.Select(message => message.Text);

    private (FakeClient, AcceptEngine, Activation) Create()
    {
        clock.Now = 0;
        messages.Clear();
        var created = new AcceptEngine(null, () => clock.Now, () => new SimulatedSignal(clock));
        created.StatusChanged += messages.Add;
        return (new FakeClient(clock), created, created.Activate()!);
    }

    protected void Restart() => (client, engine, activation) = Create();

    protected void RunUntil(double seconds, Action<double>? onWait = null)
    {
        Signal.StopAt = seconds;
        Signal.OnWait = onWait;
        engine.Run(client, activation);
    }

    protected void AssertAccepts(params double[] times) => Assert.Sequence(times, client.Accepts);

    protected int IndexOf(string text)
    {
        int index = Texts.ToList().IndexOf(text);
        Assert.True(index >= 0, "Falta el mensaje: " + text);
        return index;
    }
}

internal sealed class AcceptEngineTests : EngineTestBase
{
    private static Action Throw(ErrorKind kind) => () => throw new ClientException(kind);

    [Test]
    public void DisabledNeverReadsOrAccepts()
    {
        engine.Deactivate();
        engine.Run(client, activation);
        Assert.Equal(0, client.Reads);
        AssertAccepts();
    }

    [Test]
    public void OtherPhasesNeverAcceptAndHaveTheirOwnInterval()
    {
        foreach ((Phase phase, double interval) in new[]
                 {
                     (Phase.Lobby, 1.0), (Phase.Matchmaking, 0.5), (Phase.None, 1), (Phase.EndOfGame, 1), (Phase.InProgress, 10),
                 })
        {
            Restart();
            client.PhaseSource = () => phase;
            RunUntil(2 * interval);
            Assert.Sequence(new[] { interval, interval }, Signal.Waits, phase.ToString());
            AssertAccepts();
        }
    }

    [Test]
    public void PersistentConfirmationIsAcceptedOnceAfterOneSecond()
    {
        RunUntil(15);
        AssertAccepts(1);
        Assert.Equal(1.0, AcceptEngine.AcceptDelay);
    }

    [Test]
    public void DisablingDuringTheDelayCancels()
    {
        RunUntil(10, now =>
        {
            if (now >= 0.5)
                engine.Deactivate();
        });
        AssertAccepts();
    }

    [Test]
    public void ReactivatingDoesNotReviveTheOldActivation()
    {
        Activation? next = null;
        RunUntil(10, _ => next = engine.Activate());
        AssertAccepts();
        Assert.True(activation.Cancelled.IsSet);
        Assert.False(next!.Cancelled.IsSet);
        Assert.True(next.Generation > activation.Generation);
    }

    [Test]
    public void ConfirmationAfterAPhaseChangeIsAccepted()
    {
        client.PhaseSource = () => clock.Now is >= 3 and < 5 ? Phase.Lobby : Phase.ReadyCheck;
        RunUntil(10);
        AssertAccepts(1, 6);
    }

    [Test]
    public void TimerRestartIsANewConfirmation()
    {
        client.Ready = () => new ReadyCheck(ReadyResponse.None, clock.Now % 5);
        RunUntil(10);
        AssertAccepts(1, 6);
    }

    [Test]
    public void TimerRestartDuringTheDelayRestartsTheWait()
    {
        client.Ready = () => new ReadyCheck(ReadyResponse.None, clock.Now < 0.5 ? clock.Now + 5 : clock.Now - 0.5);
        RunUntil(6);
        AssertAccepts(1.5);
    }

    [Test]
    public void SmallTimerJitterOrMissingTimerDoesNotDuplicate()
    {
        var timers = new Queue<double>(new[] { 0.0, 0.5, 1.0, 1.0, 0.9, 1.5, 2.0, 2.5 });
        client.Ready = () => new ReadyCheck(ReadyResponse.None, timers.Count > 0 ? timers.Dequeue() : 3.0);
        RunUntil(8);
        AssertAccepts(1);
        Restart();
        client.Ready = () => new ReadyCheck(ReadyResponse.None);
        RunUntil(8);
        AssertAccepts(1);
    }

    [Test]
    public void ResponseReturningToPendingIsANewConfirmation()
    {
        client.Ready = () => new ReadyCheck(clock.Now is >= 3 and < 5 ? ReadyResponse.Accepted : ReadyResponse.None);
        RunUntil(10);
        AssertAccepts(1, 6);
    }

    [Test]
    public void NewConfirmationInTheFinalCheckGetsItsOwnDelay()
    {
        int reads = 0;
        client.Ready = () => new ReadyCheck(ReadyResponse.None, ++reads < 4 ? clock.Now : clock.Now - 1);
        RunUntil(8);
        AssertAccepts(2.5);
    }

    [Test]
    public void LostOrAnsweredConfirmationPreventsThePost()
    {
        foreach (Func<ReadyCheck?> later in new Func<ReadyCheck?>[]
                 {
                     () => null, () => new ReadyCheck(ReadyResponse.Accepted, clock.Now),
                     () => new ReadyCheck(ReadyResponse.Declined, clock.Now),
                 })
        {
            Restart();
            client.Ready = () => clock.Now < 1 ? new ReadyCheck(ReadyResponse.None, clock.Now) : later();
            RunUntil(5);
            AssertAccepts();

            // El cambio ocurre justo en la última lectura, tras el segundo de espera.
            Restart();
            int reads = 0;
            client.Ready = () => ++reads < 4 ? new ReadyCheck(ReadyResponse.None, clock.Now) : later();
            RunUntil(5);
            Assert.True(reads >= 4);
            AssertAccepts();
        }
    }

    [Test]
    public void PhaseIsCheckedAgainBeforeThePost()
    {
        int reads = 0;
        client.PhaseSource = () => ++reads >= 4 ? Phase.Lobby : Phase.ReadyCheck;
        RunUntil(5);
        AssertAccepts();
    }

    [Test]
    public void DisablingInsideTheFinalReadPreventsThePost()
    {
        int reads = 0;
        client.Ready = () =>
        {
            if (++reads == 4)
                engine.Deactivate();
            return new ReadyCheck(ReadyResponse.None, clock.Now);
        };
        RunUntil(5);
        Assert.Equal(4, reads);
        AssertAccepts();
    }

    [Test]
    public void TimeoutIsRetriedOnceOnlyIfStillPending()
    {
        client.AcceptEffect = () =>
        {
            if (client.Accepts.Count == 1)
                throw new ClientException(ErrorKind.Timeout);
        };
        RunUntil(8);
        AssertAccepts(1, 2);

        foreach (ReadyResponse response in new[] { ReadyResponse.Accepted, ReadyResponse.Declined })
        {
            Restart();
            client.AcceptEffect = () =>
            {
                client.Ready = () => new ReadyCheck(response, clock.Now);
                throw new ClientException(ErrorKind.Timeout);
            };
            RunUntil(8);
            AssertAccepts(1);
        }
    }

    [Test]
    public void TwoTimeoutsStopUntilANewConfirmation()
    {
        client.AcceptEffect = Throw(ErrorKind.Timeout);
        RunUntil(8);
        AssertAccepts(1, 2);
        Assert.Equal(Messages.AcceptFailed, engine.Current.Failure);

        Restart();
        client.Ready = () => new ReadyCheck(ReadyResponse.None, clock.Now % 5);
        client.AcceptEffect = () =>
        {
            if (clock.Now < 5)
                throw new ClientException(ErrorKind.Timeout);
        };
        RunUntil(10);
        AssertAccepts(1, 2, 6);
    }

    [Test]
    public void OtherFailuresAreNotRetried()
    {
        foreach ((ErrorKind kind, string text) in new[]
                 {
                     (ErrorKind.Http, Messages.AcceptFailed), (ErrorKind.Auth, Messages.AcceptFailed),
                     (ErrorKind.Connection, Messages.AcceptFailed),
                     (ErrorKind.Unconfirmed, Messages.ForError(ErrorKind.Unconfirmed)),
                 })
        {
            Restart();
            client.AcceptEffect = Throw(kind);
            RunUntil(8);
            AssertAccepts(1);
            Assert.Equal(text, engine.Current.Failure);
            Assert.Equal(kind is ErrorKind.Auth or ErrorKind.Connection ? 1 : 0, client.Disconnects);
        }
    }

    [Test]
    public void OldMessagesAreNotCurrent()
    {
        var old = new StatusMessage(activation.Generation, "viejo", Tone.Error, fatal: true);
        Assert.True(engine.IsCurrent(old));
        engine.Deactivate();
        Assert.False(engine.IsCurrent(old));
        Activation next = engine.Activate()!;
        Assert.False(engine.IsCurrent(old));
        Assert.True(engine.IsCurrent(new StatusMessage(next.Generation, "nuevo", Tone.Normal)));
        next.Cancelled.Set();
        Assert.False(engine.IsCurrent(new StatusMessage(next.Generation, "nuevo", Tone.Normal)));
        Assert.True(engine.IsCurrent(new StatusMessage(next.Generation, "fatal", Tone.Error, fatal: true)));
    }

    [Test]
    public void RepeatedStatusIsSentOnce()
    {
        client.PhaseSource = () => Phase.Lobby;
        RunUntil(10);
        Assert.Sequence(new[] { Messages.ForPhase(Phase.Lobby).Text }, Texts);
    }

    [Test]
    public void MissingClientUsesABoundedBackoff()
    {
        client.Connected = false;
        client.ConnectResult = () => false;
        RunUntil(50);
        Assert.Sequence(new double[] { 1, 2, 4, 8, 15, 15, 15 }, Signal.Waits);
        Restart();
        client.Connected = false;
        client.FastReconnect = true;
        client.ConnectResult = () => false;
        RunUntil(4);
        Assert.Sequence(new double[] { 1, 1, 1, 1 }, Signal.Waits);
    }

    [Test]
    public void ErrorsUseTheBackoffAndRecover()
    {
        foreach (ErrorKind kind in new[] { ErrorKind.Auth, ErrorKind.Connection, ErrorKind.Timeout, ErrorKind.Http, ErrorKind.Data })
        {
            Restart();
            client.PhaseSource = () => throw new ClientException(kind);
            RunUntil(3);
            Assert.Sequence(new double[] { 1, 2 }, Signal.Waits);
            AssertAccepts();
        }
        Restart();
        int reads = 0;
        client.PhaseSource = () => ++reads == 1 ? throw new ClientException(ErrorKind.Auth, 401) : Phase.ReadyCheck;
        RunUntil(8);
        AssertAccepts(2);
        Assert.True(Texts.First().EndsWith("(HTTP 401)", StringComparison.Ordinal));
        Assert.Equal(1, client.Disconnects);
    }
}

internal sealed class GamePauseTests : EngineTestBase
{
    private void Games(params IPauseWait?[] waits)
    {
        var queue = new Queue<IPauseWait?>(waits);
        client.Game = () => queue.Count > 0 ? queue.Dequeue() : null;
    }

    [Test]
    public void OpenGameIsNotQueriedAndResumesWithANewDelay()
    {
        var game = new FakePause(() =>
        {
            Assert.Equal(0, client.Reads);
            Assert.Equal(0, Signal.Waits.Count);
            Assert.True(engine.IsActive);
            clock.Now = 600;
        });
        Games(game);
        RunUntil(603);
        AssertAccepts(601);
        Assert.Equal(1, client.Disconnects);
        Assert.True(game.Closed && activation.Pause == null);
    }

    [Test]
    public void GameAfterAcceptingPausesThenAcceptsTheNextConfirmation()
    {
        client.PhaseSource = () => clock.Now is >= 2 and < 600 ? Phase.InProgress : Phase.ReadyCheck;
        client.Ready = () => new ReadyCheck(ReadyResponse.None);
        var game = new FakePause(() => clock.Now = 600);
        Games(null, game);
        RunUntil(603);
        AssertAccepts(1, 601);
    }

    [Test]
    public void ServerConfirmationIsShownThenKeptWhilePaused()
    {
        client.Confirmed = () => clock.Now >= 1.5;
        client.PhaseSource = () => clock.Now >= 2.5 ? Phase.InProgress : Phase.ReadyCheck;
        client.Ready = () => new ReadyCheck(ReadyResponse.None);
        Games(null, new FakePause(engine.Deactivate));
        RunUntil(20);
        AssertAccepts(1);
        Assert.True(IndexOf(Messages.Sent) < IndexOf(Messages.ServerConfirmed));
        Assert.True(IndexOf(Messages.ServerConfirmed) < IndexOf(Messages.AcceptedPaused));
        Assert.False(Texts.Contains(Messages.Paused));
        Assert.Equal(1, Logs.Count("confirmada por el servidor"));
    }

    [Test]
    public void ConfirmationSeenOnlyAtTheGameStartMarksThePause()
    {
        bool started = false;
        client.Confirmed = () => started;
        client.PhaseSource = () => clock.Now >= 1.4 ? Phase.InProgress : Phase.ReadyCheck;
        client.Game = () =>
        {
            if (clock.Now < 1.4)
                return null;
            started = true;
            return new FakePause(engine.Deactivate);
        };
        RunUntil(20);
        IndexOf(Messages.AcceptedPaused);
    }

    [Test]
    public void ManualUnconfirmedOrUnknownAcceptanceIsNotShownAsConfirmed()
    {
        foreach ((bool? confirmed, ReadyResponse response, string expected) in new (bool?, ReadyResponse, string)[]
                 {
                     (true, ReadyResponse.Accepted, Messages.Accepted), (false, ReadyResponse.None, Messages.Sent),
                     (null, ReadyResponse.None, Messages.Accepted),
                 })
        {
            Restart();
            client.Confirmed = () => confirmed;
            client.PhaseSource = () => clock.Now >= 2.5 ? Phase.InProgress : Phase.ReadyCheck;
            client.Ready = () => new ReadyCheck(response);
            Games(null, new FakePause(engine.Deactivate));
            RunUntil(20);
            IndexOf(expected);
            IndexOf(Messages.Paused);
            Assert.False(Texts.Contains(Messages.ServerConfirmed) || Texts.Contains(Messages.AcceptedPaused));
        }
    }

    private void Requeue(bool confirmed, ReadyResponse response, double lobbyAt = 100)
    {
        client.Confirmed = () => confirmed;
        client.PhaseSource = () => clock.Now < 4 ? Phase.ReadyCheck : clock.Now < lobbyAt ? Phase.Matchmaking : Phase.Lobby;
        client.Ready = () => clock.Now < 3 ? new ReadyCheck(response) : null;
        RunUntil(9);
    }

    [Test]
    public void ReturningToTheQueueAfterAnUnconfirmedSendIsExplained()
    {
        Requeue(confirmed: false, ReadyResponse.None, lobbyAt: 6);
        AssertAccepts(1);
        Assert.False(Texts.Contains(Messages.ForPhase(Phase.Matchmaking).Text));
        Assert.True(IndexOf(Messages.Requeued) < IndexOf(Messages.ForPhase(Phase.Lobby).Text));
        Assert.Equal(1, Logs.Count("Vuelta a la cola"));
        Assert.False(engine.Requeued || engine.UnconfirmedSend);
    }

    [Test]
    public void ConfirmedOrManualAcceptanceNeverReportsARequeue()
    {
        Requeue(confirmed: true, ReadyResponse.None);
        Assert.False(Texts.Contains(Messages.Requeued));
        IndexOf(Messages.ForPhase(Phase.Matchmaking).Text);
        Restart();
        Requeue(confirmed: false, ReadyResponse.Accepted);
        Assert.False(Texts.Contains(Messages.Requeued));
    }

    [Test]
    public void DisablingDuringTheGamePreventsResuming()
    {
        var game = new FakePause(engine.Deactivate);
        Games(game);
        RunUntil(20);
        Assert.True(game.Cancelled && game.Closed);
        Assert.Equal(0, client.Reads);
        Assert.False(Texts.Contains(Messages.Resuming));
    }

    [Test]
    public void DisablingBeforeTheWaitStartsCannotBlockTheWorker()
    {
        var game = new FakePause();
        client.Game = () =>
        {
            engine.Deactivate();
            return game;
        };
        RunUntil(20);
        Assert.False(game.Entered.IsSet);
        Assert.True(game.Closed);
        Assert.Equal(0, client.Reads);
    }

    [Test]
    public void FastReactivationEndsTheOldWaitAndPausesTheNewOne()
    {
        Activation? next = null;
        var first = new FakePause(() => next = engine.Activate());
        Games(first);
        RunUntil(20);
        Assert.True(first.Cancelled && first.Closed);
        var second = new FakePause(engine.Deactivate);
        Games(second);
        engine.Run(client, next!);
        Assert.True(second.Entered.IsSet && second.Cancelled);
        Assert.Equal(0, client.Reads);
    }

    [Test]
    public void RestartedGameIsCheckedBeforeAnyRequest()
    {
        var second = new FakePause(engine.Deactivate);
        Games(new FakePause(() => { }), second);
        RunUntil(20);
        Assert.True(second.Entered.IsSet);
        Assert.Equal(0, client.Reads);
    }

    [Test]
    public void GameOpenedWhileTheClientWasMissingStillPauses()
    {
        client.Connected = false;
        client.ConnectResult = () => false;
        var game = new FakePause(engine.Deactivate);
        Games(null, game);
        RunUntil(20);
        Assert.Equal(1, client.Connects);
        Assert.True(game.Closed);
    }

    [Test]
    public void DeniedPauseIsShownOnceAndFallsBackToSlowReads()
    {
        client.PhaseSource = () => Phase.InProgress;
        client.Game = () => throw new Win32Exception(5, "private details");
        RunUntil(20);
        Assert.Equal(1, Logs.All.Count);
        Assert.Equal(0, Logs.Count("private details"));
        IndexOf(Messages.PauseUnavailable);
        Assert.Sequence(new double[] { 10, 10 }, Signal.Waits);
        AssertAccepts();
    }

    [Test]
    public void FailedWaitReleasesItsHandles()
    {
        var game = new FakePause(() => throw new System.IO.IOException());
        Games(game);
        client.PhaseSource = () => Phase.Lobby;
        RunUntil(2);
        Assert.True(game.Closed && activation.Pause == null);
        IndexOf(Messages.ForPhase(Phase.Lobby).Text);
    }
}

/// <summary>Motor con su hilo real y señales reales.</summary>
internal sealed class EngineThreadTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly FakeClient client = new(new SimulatedClock());
    private readonly List<StatusMessage> messages = new();
    private readonly AcceptEngine engine;

    public EngineThreadTests()
    {
        engine = new AcceptEngine(() => client);
        engine.StatusChanged += message =>
        {
            lock (messages)
                messages.Add(message);
        };
        engine.Start();
    }

    public void Dispose()
    {
        engine.Stop();
        Assert.True(engine.Join(Limit), "Hilo residual");
    }

    [Test]
    public void IdleEngineStopsWithoutCreatingAClient()
    {
        engine.Stop();
        Assert.True(engine.Join(Limit));
        Assert.False(engine.WorkerAlive || client.Closed);
        Assert.True(engine.Activate() == null);
    }

    [Test]
    public void StopDuringAReadNeverAccepts()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        client.PhaseSource = () =>
        {
            entered.Set();
            release.Wait(3000);
            return Phase.ReadyCheck;
        };
        engine.Activate();
        Assert.True(entered.Wait(3000));
        engine.Stop();
        release.Set();
        Assert.True(engine.Join(Limit));
        Assert.True(client.Closed);
        Assert.Equal(0, client.Accepts.Count);
    }

    [Test]
    public void DisablingDuringThePostDiscardsItsLateResult()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        client.AcceptEffect = () =>
        {
            entered.Set();
            release.Wait(3000);
        };
        engine.Activate();
        Assert.True(entered.Wait(3000));
        engine.Deactivate();
        release.Set();
        engine.Stop();
        Assert.True(engine.Join(Limit));
        Assert.Equal(1, client.Accepts.Count);
        Assert.False(messages.Any(message => message.Text is Messages.Accepted or Messages.Sent));
    }

    [Test]
    public void UnexpectedErrorStopsTheActivationWithoutItsMessageAndCanRestart()
    {
        client.PhaseSource = () => throw new InvalidOperationException("FAKE_SECRET");
        Activation first = engine.Activate()!;
        Assert.Eventually(() =>
        {
            lock (messages)
                return messages.Any(message => message.Fatal);
        }, "Sin aviso de error");
        Assert.True(first.Cancelled.IsSet);
        Assert.False(engine.IsActive);
        Assert.Equal(1, Logs.Count("InvalidOperationException"));
        Assert.Equal(0, Logs.Count("FAKE_SECRET"));
        client.PhaseSource = () => Phase.Lobby;
        engine.Activate();
        Assert.Eventually(() => client.Connected, "No se pudo volver a activar");
    }

    [Test]
    public void StopEndsAGameWait()
    {
        var game = new FakePause();
        client.Game = () => game;
        engine.Activate();
        Assert.True(game.Entered.Wait(3000));
        engine.Stop();
        Assert.True(engine.Join(Limit));
        Assert.True(game.Closed && client.Closed);
        Assert.Equal(0, client.Reads);
    }
}
