using System;
using System.ComponentModel;
using System.IO;
using System.Text;

namespace TftAutoAccept.Tests;

internal sealed class FakeAuth : IAuthProvider
{
    public Func<bool> ConnectResult { get; set; } = () => true;

    public Func<ICancelSignal, string> Token { get; set; } = _ => "opaque-rso-token";

    public string Account { get; set; } = Sample.Subject;

    public int Connects { get; private set; }

    public int Disconnects { get; private set; }

    public bool Connected { get; private set; }

    public string? Subject => Connected ? Account : null;

    public bool Connect(ICancelSignal cancelled)
    {
        cancelled.Check();
        Connects++;
        return Connected = ConnectResult();
    }

    public string GetToken(ICancelSignal cancelled) => Token(cancelled);

    public void Disconnect()
    {
        Connected = false;
        Disconnects++;
    }
}

internal sealed class FakeBackend : IBackend
{
    public Action ReadEffect { get; set; } = () => { };

    /// <summary>Recibe la comprobación previa; por defecto la respeta y envía.</summary>
    public Action<Func<bool>> AcceptEffect { get; set; } = beforePost =>
    {
        if (!beforePost())
            throw new ClientException(ErrorKind.Cancelled);
    };

    public int Reads { get; private set; }

    public int Accepts { get; private set; }

    public int Closes { get; private set; }

    public void ReadPlayer(ICancelSignal cancelled)
    {
        Reads++;
        ReadEffect();
    }

    public void Accept(ICancelSignal cancelled, Func<bool> beforePost)
    {
        Accepts++;
        AcceptEffect(beforePost);
    }

    public void Close() => Closes++;
}

internal sealed class FakeInfo : ConnectionInfoReader
{
    public FakeInfo() : base("unused")
    {
    }

    public ConnectionInfo? Value { get; set; } = new(Sample.Host, Sample.Subject);

    public int Reads { get; private set; }

    public override ConnectionInfo? Read()
    {
        Reads++;
        return Value;
    }
}

internal sealed class MemoryLog : TftLog
{
    public MemoryLog(Func<double> clock, string path = @"C:\unused\TFT.log") : base(path, clock)
    {
    }

    public Action PollEffect { get; set; } = () => { };

    public int Polls { get; private set; }

    public override void Poll(ICancelSignal? cancelled = null)
    {
        Polls++;
        PollEffect();
    }
}

internal sealed class StandaloneTftClientTests
{
    private readonly SimulatedClock clock = new();
    private readonly MemoryLog log;
    private readonly FakeAuth auth = new();
    private readonly FakeBackend backend = new();
    private readonly FakeInfo info = new();
    private readonly CancelSignal signal = new();
    private readonly StandaloneTftClient client;
    private Func<ICancelSignal, string>? tokenProvider;
    private Func<Membership?>? membershipProvider;
    private int backends;
    private int? process = 123;

    public StandaloneTftClientTests()
    {
        log = new MemoryLog(() => Sample.Base + clock.Now);
        Sample.Found(log);
        client = new StandaloneTftClient(log, info, () => process, auth, (host, subject, token, membership) =>
        {
            Assert.Equal((Sample.Host, Sample.Subject), (host, subject));
            tokenProvider = token;
            membershipProvider = membership;
            backends++;
            return backend;
        });
        Assert.True(client.Connect(signal));
    }

    [Test]
    public void WaitingDistinguishesLauncherAndMetadataAndLogsEachReasonOnce()
    {
        client.Disconnect();
        auth.ConnectResult = () => false;
        Assert.False(client.Connect(signal));
        Assert.False(client.Connect(signal));
        Assert.Equal("launcher", client.PendingReason);
        Assert.Equal(1, Logs.Count("launcher"));
        auth.ConnectResult = () => true;
        info.Value = null;
        Assert.False(client.Connect(signal));
        Assert.Equal("metadata", client.PendingReason);
        Assert.Equal(0, Logs.Count(Sample.Subject) + Logs.Count("opaque-rso-token"));
    }

    [Test]
    public void ReconnectingReusesTheBackendAndReadsCurrentTokens()
    {
        Assert.True(client.Connect(signal));
        Assert.Equal(1, backends);
        auth.Token = _ => "current";
        Assert.Equal("current", tokenProvider!(signal));
        auth.Token = _ => "rotated";
        Assert.Equal("rotated", tokenProvider!(signal));
        log.Membership = new Membership(Sample.Subject, Sample.Party);
        Assert.True(ReferenceEquals(log.Membership, membershipProvider!()));
    }

    [Test]
    public void GameInProgressNeverOpensAuthOrBackend()
    {
        var game = new MemoryLog(() => 0) { Phase = Phase.InProgress };
        var idle = new FakeAuth();
        var playing = new StandaloneTftClient(game, info, () => 9, idle, (_, _, _, _) => throw new AssertionException("HTTP"));
        int reads = info.Reads;
        Assert.True(playing.Connect(signal));
        Assert.Equal(Phase.InProgress, playing.GetPhase(signal));
        Assert.Equal((0, reads), (idle.Connects, info.Reads));
    }

    [Test]
    public void LateLauncherRecoversWithoutRestartingTheGame()
    {
        client.Disconnect();
        int attempts = 0;
        auth.ConnectResult = () => ++attempts == 3;
        Assert.False(client.Connect(signal));
        clock.Now = 86400;
        Assert.False(client.Connect(signal));
        Assert.False(client.PendingMessage.Contains("Reinicia"));
        Assert.True(client.Connect(signal));
    }

    [Test]
    public void AnotherAccountIsRejectedBeforeCreatingTheBackend()
    {
        client.Disconnect();
        auth.Account = Sample.Other;
        int reads = backend.Reads;
        Assert.Fails(ErrorKind.Auth, () => client.Connect(signal));
        Assert.Equal((1, reads), (backends, backend.Reads));
    }

    [Test]
    public void FailedValidationClosesHttpAndCanRecover()
    {
        client.Disconnect();
        int closes = backend.Closes;
        backend.ReadEffect = () => throw new ClientException(ErrorKind.Connection);
        Assert.Fails(ErrorKind.Connection, () => client.Connect(signal));
        Assert.Equal(closes + 1, backend.Closes);
        Assert.False(client.BackendReady || client.Connected);
        backend.ReadEffect = () => { };
        Assert.True(client.Connect(signal));
    }

    [Test]
    public void SendsOncePerConfirmationAndAcceptsALaterOne()
    {
        client.Accept(signal);
        client.Accept(signal);
        Assert.Equal(1, backend.Accepts);
        client.Disconnect();
        Assert.True(client.Connect(signal));
        client.Accept(signal);
        Assert.Equal(1, backend.Accepts, "Reconectar no permite duplicar");
        clock.Now = 2;
        log.ConsumeLobby(Sample.Line("Matchmaking Update[MATCHMAKING] for PlayerId[123]", 2));
        Sample.Found(log, 2);
        client.Accept(signal);
        Assert.Equal(2, backend.Accepts);
    }

    [Test]
    public void DisabledStaleAnsweredOrMissingConfirmationNeverSends()
    {
        foreach (string reason in new[] { "disabled", "stale", "accepted", "declined", "missing" })
        {
            log.Reset();
            clock.Now = 0;
            Sample.Found(log);
            var current = new CancelSignal();
            if (reason == "disabled") current.Set();
            if (reason == "stale") clock.Now = 11;
            if (reason == "accepted") log.Response = ReadyResponse.Accepted;
            if (reason == "declined") log.Response = ReadyResponse.Declined;
            if (reason == "missing") log.Reset();
            Assert.Fails(ErrorKind.Cancelled, () => client.Accept(current), reason);
        }
        Assert.Equal(0, backend.Accepts);
    }

    [Test]
    public void ManualDeclineDuringTheReadIsSeenBeforeThePost()
    {
        backend.AcceptEffect = beforePost =>
        {
            log.Response = ReadyResponse.Declined;
            Assert.False(beforePost());
            throw new ClientException(ErrorKind.Cancelled);
        };
        Assert.Fails(ErrorKind.Cancelled, () => client.Accept(signal));
        Assert.True(client.AttemptedId == null);
    }

    [Test]
    public void AnyFailureAfterThePostStartsCannotDuplicateIt()
    {
        foreach ((ErrorKind kind, ErrorKind reported) in new[]
                 {
                     (ErrorKind.Timeout, ErrorKind.Unconfirmed), (ErrorKind.Connection, ErrorKind.Connection),
                     (ErrorKind.Cancelled, ErrorKind.Cancelled),
                 })
        {
            clock.Now += 20;
            log.ConsumeLobby(Sample.Line("Matchmaking Update[MATCHMAKING] for PlayerId[123]", clock.Now));
            Sample.Found(log, clock.Now);
            int before = backend.Accepts;
            backend.AcceptEffect = beforePost =>
            {
                Assert.True(beforePost());
                throw new ClientException(kind);
            };
            Assert.Fails(reported, () => client.Accept(signal));
            client.Disconnect();
            Assert.True(client.Connect(signal));
            Assert.Fails(ErrorKind.Unconfirmed, () => client.Accept(signal));
            Assert.Equal(before + 1, backend.Accepts);
        }
    }

    [Test]
    public void FailureBeforeThePostDoesNotConsumeTheAttempt()
    {
        Action<Func<bool>> send = backend.AcceptEffect;
        foreach (ErrorKind kind in new[] { ErrorKind.Timeout, ErrorKind.Auth })
        {
            backend.AcceptEffect = _ => throw new ClientException(kind);
            Assert.Fails(kind, () => client.Accept(signal));
            Assert.True(client.AttemptedId == null);
        }
        backend.AcceptEffect = send;
        client.Accept(signal);
        Assert.Equal(log.CheckId, client.AttemptedId);
    }

    [Test]
    public void ServerConfirmationCountsOnlyForTheCheckThisProgramSent()
    {
        Assert.Equal(false, client.AcceptConfirmed());
        log.ServerConfirmedId = log.CheckId;
        Assert.Equal(false, client.AcceptConfirmed(), "Aceptación manual");
        client.Accept(signal);
        Assert.Equal(true, client.AcceptConfirmed());
        log.ServerConfirmedId = (99, 1);
        Assert.Equal(false, client.AcceptConfirmed());
    }

    [Test]
    public void MissingOrRestartedGameDisconnects()
    {
        foreach (int? current in new int?[] { null, 456 })
        {
            process = current;
            Assert.Fails(ErrorKind.Connection, () => client.GetPhase(signal));
            Assert.False(client.Connected);
        }
    }

    [Test]
    public void SystemFailuresAreSanitized()
    {
        log.PollEffect = () => throw new UnauthorizedAccessException("secret");
        Assert.False(Assert.Fails(ErrorKind.Log, () => client.GetPhase(signal)).ToString().Contains("secret"));
        var failing = new StandaloneTftClient(log, info, () => throw new Win32Exception(5), auth);
        Assert.Fails(ErrorKind.Discovery, () => failing.Connect(signal));
        Assert.False(failing.FastReconnect);
    }

    [Test]
    public void FastReconnectOnlyWhileTheGameIsRunning()
    {
        Assert.True(client.FastReconnect);
        process = null;
        Assert.False(client.FastReconnect);
    }

    [Test]
    public void ClientWaitWatchesTheLogFolderOnlyIfItExists()
    {
        using var folder = new TemporaryFolder();
        string? watched = null;
        StandaloneTftClient Create(string path) => new(new MemoryLog(() => 0, path), info, () => null, auth,
            createWait: (directory, id) =>
            {
                Assert.True(id == null);
                watched = directory;
                return new DirectoryWait(directory);
            });
        IPauseWait wait = Create(folder.File("TFT.log")).ClientWait(1)!;
        wait.Close();
        Assert.Equal(folder.FullPath, watched);
        Assert.True(Create(Path.Combine(folder.FullPath, "missing", "TFT.log")).ClientWait(1) == null);
    }

    [Test]
    public void CloseReleasesEverythingAndCanBeRepeated()
    {
        client.Close();
        client.Close();
        Assert.Equal(1, backend.Closes);
        Assert.True(auth.Disconnects >= 1);
        Assert.False(client.Connected || client.BackendReady);
    }
}

internal sealed class ConnectionInfoReaderTests : IDisposable
{
    private readonly TemporaryFolder folder = new();

    private string LogFile => folder.File("TFT.log");

    public void Dispose() => folder.Dispose();

    private static string Request(string operation, string method, string path) =>
        $"[2026.11.14-17.14.00:000][ 1]RGIOPHttp: UTFTPartiesService::{operation}: Query Start | {method} "
        + $"https://{Sample.Host}{path} | SessionId: hidden\r\n";

    private static readonly string Content =
        Request("SetPlayer", "PUT", "/parties-ledge/v1/players/" + Sample.Subject)
        + Request("SetGameMode", "PUT", $"/parties-ledge/v1/parties/{Sample.Party}/gamemode");

    private ConnectionInfo? Read(string content)
    {
        File.WriteAllText(LogFile, content);
        return new ConnectionInfoReader(LogFile).Read();
    }

    private static void AssertFound(ConnectionInfo? info) =>
        Assert.Equal((Sample.Host, Sample.Subject), (info?.Host, info?.Subject));

    [Test]
    public void OnlyTheOwnPutWithAMatchingRiotHostIsAccepted()
    {
        AssertFound(Read(Content));
        Assert.True(Read(Content.Replace("RGIOPHttp:", "PlayerChat:")) == null);
        Assert.True(Read(Content.Replace(Sample.Host, Sample.Host + ".evil")) == null);
        Assert.True(Read(Content.Replace("PUT https://" + Sample.Host + "/parties-ledge/v1/players", "GET https://" + Sample.Host + "/parties-ledge/v1/players")) == null);
        Assert.True(Read(Request("SetPlayer", "PUT", "/parties-ledge/v1/players/" + Sample.Subject)) == null);
    }

    [Test]
    public void DataIsReadIncrementallyAndThenKept()
    {
        File.WriteAllText(LogFile, "");
        var reader = new ConnectionInfoReader(LogFile);
        Assert.True(reader.Read() == null);
        File.AppendAllText(LogFile, Content);
        AssertFound(reader.Read());
        File.Delete(LogFile);
        AssertFound(reader.Read());
    }

    [Test]
    public void DataAfterTheFirstReadIsFoundByTheNextOne()
    {
        File.WriteAllText(LogFile, new string('x', ConnectionInfoReader.MaxBytesPerRead) + "\n" + Content);
        var reader = new ConnectionInfoReader(LogFile);
        Assert.True(reader.Read() == null);
        AssertFound(reader.Read());
        AssertFound(Read(Content + new string('x', ConnectionInfoReader.MaxBytesPerRead + 10)));
    }

    [Test]
    public void LateStartAcceptsWithTheExistingLogAndLeavesNoFiles()
    {
        File.WriteAllText(LogFile, Content + Sample.Line("Match found, showing AFK Check Modal") + "\n", new UTF8Encoding(false));
        var backend = new FakeBackend();
        var client = new StandaloneTftClient(new TftLog(LogFile, () => Sample.Base), findProcess: () => 123,
            auth: new FakeAuth(), createBackend: (_, _, _, _) => backend);
        var signal = new CancelSignal();
        Assert.True(client.Connect(signal));
        Assert.True(client.GetReadyCheck(signal)!.Pending);
        client.Accept(signal);
        client.Accept(signal);
        client.Close();
        Assert.Equal(1, backend.Accepts);
        Assert.Equal(1, Directory.GetFileSystemEntries(folder.FullPath).Length);
    }
}
