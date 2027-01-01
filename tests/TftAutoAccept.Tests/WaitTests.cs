using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace TftAutoAccept.Tests;

internal sealed class DirectoryWaitTests : IDisposable
{
    private readonly TemporaryFolder folder = new();

    public void Dispose() => folder.Dispose();

    [Test]
    public void WriteWakesAndArmDiscardsOldNotices()
    {
        string file = folder.File("TFT.log");
        File.WriteAllText(file, "");
        var wait = new DirectoryWait(folder.FullPath);
        // Con el archivo abierto, Windows solo avisa si la escritura se vuelca a
        // disco. Lo que no avise lo cubre la relectura periódica de GameWait.
        using (var writer = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            Assert.Equal(WaitOutcome.TimedOut, wait.Wait(0.05));
            writer.WriteByte(1);
            writer.Flush(flushToDisk: true);
            Assert.Equal(WaitOutcome.Changed, wait.Wait(3));
            wait.Arm();
            Assert.Equal(WaitOutcome.TimedOut, wait.Wait(0.05));
            writer.WriteByte(1);
            writer.Flush(flushToDisk: true);
            Assert.Equal(WaitOutcome.Changed, wait.Wait(3));
        }
        wait.Close();
        wait.Close();
    }

    [Test]
    public void CancelEndsALongWait()
    {
        var wait = new DirectoryWait(folder.FullPath);
        var outcome = WaitOutcome.TimedOut;
        var thread = new Thread(() => outcome = wait.Wait(30));
        thread.Start();
        Thread.Sleep(50);
        wait.Cancel();
        Assert.True(thread.Join(2000));
        Assert.Equal(WaitOutcome.Cancelled, outcome);
        wait.Close();
    }

    [Test]
    public void ProcessExitWakes()
    {
        using Process child = Helper.Start();
        var wait = new DirectoryWait(folder.FullPath, child.Id);
        Assert.Equal(WaitOutcome.TimedOut, wait.Wait(0.05));
        Helper.Stop(child);
        Assert.Equal(WaitOutcome.ProcessExited, wait.Wait(3));
        wait.Close();
    }

    [Test]
    public void MissingFolderOrProcessIsASystemError()
    {
        foreach (Action create in new Action[]
                 {
                     () => _ = new DirectoryWait(folder.File("missing")), () => _ = new DirectoryWait(folder.FullPath, -4),
                 })
        {
            try
            {
                create();
            }
            catch (Exception error)
            {
                Assert.True(SystemErrors.Matches(error), error.GetType().Name);
                continue;
            }
            throw new AssertionException("Se esperaba un error");
        }
    }

    [Test]
    public void ProcessListFindsThisProcessWithItsParent()
    {
        using Process current = Process.GetCurrentProcess();
        Assert.Equal(true, Native.FindProcess(current.ProcessName.ToUpperInvariant() + ".EXE") != null);
        Assert.Equal(null, Native.FindProcess("no-existe-" + Guid.NewGuid() + ".exe"));
        int parent = 0;
        using Process child = Helper.Start();
        Native.VisitProcesses((id, owner, _) =>
        {
            if (id == child.Id)
                parent = owner;
            return true;
        });
        Helper.Stop(child);
        Assert.Equal(current.Id, parent);
    }
}

/// <summary>Proceso propio que termina al cerrar su entrada.</summary>
internal static class Helper
{
    public const string Option = "--helper";

    public static Process Start() => Process.Start(new ProcessStartInfo(typeof(Helper).Assembly.Location, Option)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
    })!;

    /// <summary>
    /// Ignora lo que reciba: con la consola en UTF-8, .NET Framework escribe
    /// una marca de 3 bytes en la entrada del proceso nada más iniciarlo.
    /// </summary>
    public static int WaitForEnd()
    {
        using Stream input = Console.OpenStandardInput();
        var buffer = new byte[64];
        while (input.Read(buffer, 0, buffer.Length) > 0)
        {
        }
        return 0;
    }

    public static void Stop(Process process)
    {
        if (!process.HasExited)
            process.StandardInput.Close();
        Assert.True(process.WaitForExit(5000), "Proceso auxiliar residual");
    }
}

internal sealed class GameWaitTests
{
    private sealed class FakeChangeWait : IChangeWait
    {
        private readonly Queue<WaitOutcome> outcomes;

        public FakeChangeWait(params WaitOutcome[] outcomes) => this.outcomes = new Queue<WaitOutcome>(outcomes);

        public List<string> Steps { get; } = new();

        public void Arm() => Steps.Add("arm");

        public WaitOutcome Wait(double seconds)
        {
            Assert.Equal(GameWait.Recheck, seconds);
            Steps.Add("wait");
            return outcomes.Dequeue();
        }

        public void Cancel() => Steps.Add("cancel");

        public void Close() => Steps.Add("close");
    }

    private static MemoryLog Playing(int pollsUntilEnd = int.MaxValue, Phase end = Phase.Lobby)
    {
        var log = new MemoryLog(() => 0) { Phase = Phase.InProgress };
        log.PollEffect = () =>
        {
            if (log.Polls == pollsUntilEnd)
                log.Phase = end;
        };
        return log;
    }

    [Test]
    public void ArmsBeforeReadingAndEndsOnlyWithAPhaseChange()
    {
        var native = new FakeChangeWait(WaitOutcome.Changed, WaitOutcome.Changed);
        MemoryLog log = Playing(pollsUntilEnd: 3);
        var wait = new GameWait(log, native);
        wait.Wait();
        wait.Close();
        Assert.Sequence(new[] { "arm", "wait", "arm", "wait", "arm", "close" }, native.Steps);
        Assert.Equal(0, Logs.All.Count);
    }

    [Test]
    public void MissingNoticeIsCoveredByTheLocalRecheck()
    {
        MemoryLog log = Playing(pollsUntilEnd: 4, end: Phase.EndOfGame);
        new GameWait(log, new FakeChangeWait(WaitOutcome.TimedOut, WaitOutcome.TimedOut, WaitOutcome.TimedOut)).Wait();
        Assert.Equal(Phase.EndOfGame, log.Phase);
        Assert.Equal(1, Logs.Count("sin aviso de Windows"));
    }

    [Test]
    public void CancellationKeepsThePhaseAndProcessExitClearsIt()
    {
        MemoryLog log = Playing();
        new GameWait(log, new FakeChangeWait(WaitOutcome.Changed, WaitOutcome.TimedOut, WaitOutcome.Cancelled)).Wait();
        Assert.Equal(Phase.InProgress, log.Phase);
        new GameWait(log, new FakeChangeWait(WaitOutcome.ProcessExited)).Wait();
        Assert.Equal(Phase.None, log.Phase);
    }
}

/// <summary>Motor, registro, avisos de Windows y proceso reales; solo Riot está simulado.</summary>
internal sealed class WholeWorkerTests : IDisposable
{
    private readonly TemporaryFolder folder = new();
    private readonly Process game = Helper.Start();
    private readonly FakeBackend backend = new();
    private readonly List<string> texts = new();
    private readonly List<DirectoryWait> waits = new();
    private readonly AcceptEngine engine;

    public WholeWorkerTests()
    {
        Write("Entering LobbyState[ETFTLobbyState::InGame]");
        engine = new AcceptEngine(() => new StandaloneTftClient(new TftLog(LogFile, () => Sample.Base + 2), () => game.Id, new FakeAuth(), (_, _, _, _) => backend, (directory, id) =>
            {
                var wait = new DirectoryWait(directory, id);
                waits.Add(wait);
                return wait;
            }));
        engine.StatusChanged += message =>
        {
            lock (texts)
                texts.Add(message.Text);
        };
        engine.Start();
    }

    private string LogFile => folder.File("TFT.log");

    public void Dispose()
    {
        engine.Stop();
        Assert.True(engine.Join(TimeSpan.FromSeconds(5)), "Hilo residual");
        Assert.True(waits.All(wait => wait.Closed), "Espera sin cerrar");
        Assert.False(game.HasExited, "Se cerró el juego");
        Helper.Stop(game);
        game.Dispose();
        folder.Dispose();
    }

    private void Write(string message, double seconds = 0) => File.AppendAllText(LogFile, Sample.Line(message, seconds) + "\r\n");

    private int Count(string text)
    {
        lock (texts)
            return texts.Count(item => item == text);
    }

    [Test]
    public void PausesResumesAndAcceptsOnceInTheSameActivation()
    {
        Activation active = engine.Activate()!;
        Assert.Eventually(() => Count(Messages.Paused) == 1, "No entró en pausa");
        Assert.Equal(0, backend.Reads);
        Write("Entering LobbyState[ETFTLobbyState::SoloMode]");
        Assert.Eventually(() => Count(Messages.ForPhase(Phase.Lobby).Text) == 1, "No reanudó");
        Assert.True(ReferenceEquals(active, engine.Activation) && engine.IsActive);
        Write("Matchmaking Update[AFK_CHECK] for PlayerId[1]");
        Assert.Eventually(() => backend.Accepts == 1, "No aceptó");
        Thread.Sleep(1200);
        Assert.Equal(1, backend.Accepts);
        Write("Joining game server at Host[x] Port[1]");
        Assert.Eventually(() => Count(Messages.Paused) == 2, "No volvió a la pausa");
    }

    [Test]
    public void StopDuringTheGameIsImmediate()
    {
        engine.Activate();
        Assert.Eventually(() => Count(Messages.Paused) == 1, "No entró en pausa");
        engine.Stop();
        Assert.True(engine.Join(TimeSpan.FromSeconds(1)));
    }

    [Test]
    public void FastReactivationKeepsOnlyTheNewWait()
    {
        engine.Activate();
        Assert.Eventually(() => Count(Messages.Paused) == 1, "No entró en pausa");
        engine.Deactivate();
        engine.Activate();
        Assert.Eventually(() => Count(Messages.Paused) == 2, "No volvió a la pausa");
        Assert.True(waits[0].Closed);
    }
}

internal sealed class GameExitTests
{
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(300);

    private int? current;
    private int closed;

    private GameExit Create() => new(() => current, Margin, () => Interlocked.Increment(ref closed));

    [Test]
    public void NeverClosesIfTheGameWasNotSeen()
    {
        using GameExit exit = Create();
        exit.Watch();
        Thread.Sleep(600);
        Assert.Equal(0, closed);
    }

    [Test]
    public void GameOpenedLaterIsWatchedAndClosesOnce()
    {
        using GameExit exit = Create();
        exit.Watch();
        using Process game = Helper.Start();
        current = game.Id;
        exit.Watch();
        exit.Watch();
        Thread.Sleep(400);
        Assert.Equal(0, closed);
        current = null;
        Helper.Stop(game);
        exit.Watch();
        Assert.Eventually(() => closed == 1, "No avisó del cierre");
        exit.Watch();
        Thread.Sleep(500);
        Assert.Equal(1, closed);
    }

    [Test]
    public void RestartedGameKeepsTheProgramOpenUntilItCloses()
    {
        using GameExit exit = Create();
        using Process first = Helper.Start();
        using Process second = Helper.Start();
        current = first.Id;
        exit.Watch();
        current = second.Id;
        Helper.Stop(first);
        Thread.Sleep(900);
        Assert.Equal(0, closed);
        current = null;
        Helper.Stop(second);
        Assert.Eventually(() => closed == 1, "No vigiló el juego reiniciado");
    }

    [Test]
    public void UnreadableProcessOrDisposalNeverCloses()
    {
        using (GameExit exit = Create())
        {
            current = -4;
            exit.Watch();
            using Process game = Helper.Start();
            current = game.Id;
            exit.Watch();
            current = null;
            Helper.Stop(game);
        }
        Thread.Sleep(600);
        Assert.Equal(0, closed);
    }
}
