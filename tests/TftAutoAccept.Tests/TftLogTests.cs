using System;
using System.IO;
using System.Linq;
using System.Text;

namespace TftAutoAccept.Tests;

internal sealed class TftLogTests : IDisposable
{
    private const string Context = "00000000-0000-4000-8000-0000000000c1";
    private const string OtherContext = "00000000-0000-4000-8000-0000000000c2";

    private readonly TemporaryFolder folder = new();
    private readonly TftLog log;
    private double now = Sample.Base;

    public TftLogTests()
    {
        File.WriteAllText(LogFile, "");
        log = new TftLog(LogFile, () => now);
        log.Poll();
    }

    private string LogFile => folder.File("TFT.log");

    public void Dispose() => folder.Dispose();

    private void Append(params string[] messages)
    {
        foreach (string message in messages)
            File.AppendAllText(LogFile, Sample.Line(message, now - Sample.Base) + "\r\n");
        log.Poll();
    }

    private void Consume(string message, double seconds = 0) => log.ConsumeLobby(Sample.Line(message, seconds));

    [Test]
    public void ReadsOnlyNewBytes()
    {
        Append("Entering LobbyState[ETFTLobbyState::SoloMode]");
        Assert.Equal(Phase.Lobby, log.Phase);
        long offset = log.Offset;
        log.Poll();
        Assert.Equal(offset, log.Offset);
        Append("Matchmaking Update[MATCHMAKING] for PlayerId[123]");
        Assert.Equal(Phase.Matchmaking, log.Phase);
    }

    [Test]
    public void DuplicateModalLinesKeepOneIdentityAndTheFirstTimer()
    {
        Append("Matchmaking Update[AFK_CHECK] for PlayerId[123]");
        var identity = log.CheckId;
        now += 0.5;
        Append("Match found, showing AFK Check Modal");
        Assert.Equal(identity, log.CheckId);
        Assert.True(Math.Abs(log.Ready()!.Timer!.Value - 0.5) < 0.001);
    }

    [Test]
    public void StaleOrFutureConfirmationIsNotPending()
    {
        Sample.Found(log);
        foreach (double age in new[] { -1, 10, 10000.0 })
        {
            now = Sample.Base + age;
            Assert.True(log.Ready() == null);
        }
    }

    [Test]
    public void ManualResponsesAreNotPending()
    {
        foreach ((string message, ReadyResponse response) in new[]
                 {
                     ("Accepted match", ReadyResponse.Accepted), ("Declined match", ReadyResponse.Declined),
                     ("Rejected match", ReadyResponse.Declined),
                 })
        {
            log.Reset();
            Consume(message);
            Assert.Equal(ReadyResponse.None, log.Response, "Sin confirmación no hay respuesta");
            Sample.Found(log);
            Consume(message);
            Assert.Equal(response, log.Ready()!.Response);
            Assert.False(log.Ready()!.Pending);
        }
    }

    [Test]
    public void GameCannotBeRevertedByAnEmptyMatchmakingUpdate()
    {
        Sample.Found(log);
        Append("Accepted match", "Joining game server at Host[redacted] Port[123]",
            "Matchmaking Update[] for PlayerId[123]", "Entering LobbyState[ETFTLobbyState::InGame]");
        Assert.Equal(Phase.InProgress, log.Phase);
        foreach (string state in new[] { "EndOfGameInterstitial", "EndOfGameSummary" })
        {
            Append($"Entering LobbyState[ETFTLobbyState::{state}]");
            Assert.Equal(Phase.EndOfGame, log.Phase);
            Assert.True(log.Ready() == null);
        }
        Append("Entering LobbyState[ETFTLobbyState::SoloMode]");
        Assert.Equal(Phase.Lobby, log.Phase);
    }

    [Test]
    public void EmptyUpdateReturnsFromQueueToLobbyAndANewCheckHasItsOwnIdentity()
    {
        Sample.Found(log);
        var previous = log.CheckId;
        Append("Matchmaking Update[] for PlayerId[123]");
        Assert.Equal(Phase.Lobby, log.Phase);
        now += 2;
        Append("Matchmaking Update[MATCHMAKING] for PlayerId[123]", "Matchmaking Update[AFK_CHECK] for PlayerId[123]");
        Assert.False(previous == log.CheckId);
        Assert.True(log.Ready()!.Pending);
    }

    [Test]
    public void RotationAndTruncationDiscardTheOldConfirmation()
    {
        Append("Matchmaking Update[AFK_CHECK] for PlayerId[123]");
        var previous = log.CheckId;
        File.Move(LogFile, LogFile + ".old");
        // Más largo que el anterior: solo la identidad del archivo revela el cambio.
        File.WriteAllText(LogFile, Sample.Line("Entering LobbyState[ETFTLobbyState::SoloMode]") + "\n" + new string('x', 500) + "\n");
        log.Poll();
        Assert.Equal(Phase.Lobby, log.Phase);
        Append("Matchmaking Update[AFK_CHECK] for PlayerId[123]");
        Assert.False(previous == log.CheckId, "Misma hora en otro archivo es otra confirmación");
        File.WriteAllText(LogFile, "");
        log.Poll();
        Assert.Equal(Phase.None, log.Phase);
    }

    [Test]
    public void IncompleteLineWaitsForItsEnd()
    {
        string line = Sample.Line("Match found, showing AFK Check Modal");
        File.AppendAllText(LogFile, line.Substring(0, 60));
        log.Poll();
        File.AppendAllText(LogFile, line.Substring(60));
        log.Poll();
        Assert.True(log.Ready() == null);
        File.AppendAllText(LogFile, "\n");
        log.Poll();
        Assert.True(log.Ready()!.Pending);
    }

    [Test]
    public void HugeLinesAndBlockBoundariesDoNotHideEvents()
    {
        var content = new StringBuilder();
        content.Append('x', 300_000).Append('\n');
        string filler = new string('y', 997) + "\n";
        for (int index = 0; index < 400; index++)
            content.Append(filler);
        content.Append(Sample.Line("Matchmaking Update[MATCHMAKING] for PlayerId[1]")).Append('\n');
        for (int index = 0; index < 400; index++)
            content.Append(filler);
        File.AppendAllText(LogFile, content.ToString());
        log.Poll();
        Assert.Equal(Phase.Matchmaking, log.Phase);
        Assert.Equal(new FileInfo(LogFile).Length, log.Offset);
    }

    [Test]
    public void LookalikeLinesCannotCreateAConfirmation()
    {
        string valid = Sample.Line("Match found, showing AFK Check Modal");
        foreach (string line in new[]
                 {
                     valid.Replace("TFTLobbySubsystem", "TFTPlayerAFKSubsystem"), valid.Replace("2026.11.12", "2026.99.99"),
                     "Player chat: Match found, showing AFK Check Modal", "chat " + valid, valid + " extra", valid + "\n",
                 })
            log.ConsumeLobby(line);
        Assert.True(log.Ready() == null);
        Consume("Entering LobbyState[ETFTLobbyState::InGame]");
        Sample.Found(log);
        Assert.Equal(Phase.InProgress, log.Phase);
    }

    [Test]
    public void MissingFileIsASystemError()
    {
        File.Delete(LogFile);
        try
        {
            log.Poll();
        }
        catch (Exception error)
        {
            Assert.True(SystemErrors.Matches(error));
            return;
        }
        throw new AssertionException("Se esperaba un error");
    }

    // Party TFT propia

    private static string PartyMember(string subject = Sample.Subject, string party = Sample.Party, string product = "\"tft\"") =>
        $"{{\"puuid\":\"{subject}\",\"partyId\":\"{party}\",\"partyProduct\":{product},\"role\":\"LEADER\"}}";

    private static string PartyPayload(string currentParty = Sample.Party, string currentProduct = "tft", params string[] members) =>
        $"{{\"player\":{{\"puuid\":\"{Sample.Subject}\",\"parties\":[{string.Join(",", members.Length == 0 ? new[] { PartyMember() } : members)}],"
        + $"\"currentParty\":{{\"partyId\":\"{currentParty}\",\"product\":\"{currentProduct}\"}}}}}}";

    private void WriteParty(string payload, string prefix = "", string resource = "parties/v1/notifications/tft")
    {
        File.AppendAllText(LogFile, $"{prefix}[2026.12.02-11.55.40:802][509]RGIOPRms: Received RMS message ID '' for resource "
            + $"'{resource}' service 'Parties' payload '{payload}'\n");
        log.Poll();
    }

    private bool HasOwnMembership => log.Membership is { Subject: Sample.Subject, Party: Sample.Party };

    [Test]
    public void PartyNotificationSetsTheOwnMembershipUntilItChanges()
    {
        WriteParty(PartyPayload());
        Assert.True(HasOwnMembership);
        Append("Entering LobbyState[ETFTLobbyState::Frontend]", "Matchmaking Update[] for PlayerId[1]");
        Assert.True(HasOwnMembership, "Los cambios del lobby no la borran");
        WriteParty(PartyPayload(currentProduct: "lol", members: PartyMember(product: "\"lol\"")));
        Assert.True(log.Membership == null);
    }

    [Test]
    public void DoubtfulPartyNotificationsRemoveTheMembership()
    {
        foreach (string payload in new[]
                 {
                     PartyPayload(members: PartyMember(subject: Sample.Other)), PartyPayload(members: PartyMember(subject: "bad")),
                     PartyPayload(members: PartyMember(party: "bad")), PartyPayload(members: PartyMember(product: "null")),
                     PartyPayload(members: new[] { PartyMember(), PartyMember() }),
                     PartyPayload(members: new[] { PartyMember(), PartyMember(party: Sample.Other) }),
                     PartyPayload(currentParty: Sample.Other),
                     PartyPayload(members: Enumerable.Repeat(PartyMember(), 65).ToArray()),
                     "{\"player\":null}", "{}", "{not json}", "{\"x\":\"" + new string('x', 270_000) + "\"}",
                 })
        {
            WriteParty(PartyPayload());
            Assert.True(HasOwnMembership);
            WriteParty(payload);
            if (payload.Length < 100_000)
                Assert.True(log.Membership == null, payload);
            else
                log.ConsumeParty(new string('x', 270_000));
            Assert.True(log.Membership == null);
        }
    }

    [Test]
    public void PartyRequiresTheExactLoggerAndIsForgottenWithANewFile()
    {
        WriteParty(PartyPayload(), prefix: "Player chat: ");
        WriteParty(PartyPayload(), resource: "parties/v1/notifications/lol");
        Assert.True(log.Membership == null);
        WriteParty(PartyPayload());
        Assert.True(HasOwnMembership);
        File.Move(LogFile, LogFile + ".old");
        File.WriteAllText(LogFile, Sample.Line("Entering LobbyState[ETFTLobbyState::SoloMode]") + "\n");
        log.Poll();
        Assert.True(log.Membership == null);
    }

    // Confirmación del servidor

    private void Match(string phase, string context = Context, bool ready = false, string? raw = null)
    {
        string state = phase == "AFK_CHECK" ? $",\"afkCheckState\":{{\"maxAfkMillis\":10000,\"afkReady\":{(ready ? "true" : "false")}}}" : "";
        string payload = raw ?? $"{{\"counter\":1,\"phaseName\":\"{phase}\",\"queueId\":1,\"contextId\":\"{context}\"{state}}}";
        File.AppendAllText(LogFile, "[2026.12.02-12.09.50:856][478]RGIOPRms: Received RMS message ID 'abc' for resource "
            + $"'teambuilder/v1/tbdGameDtoV1/tft' service 'teambuilder' payload '{payload}'\n");
        log.Poll();
    }

    private (int, double)? MatchFound()
    {
        Consume("Matchmaking Update[MATCHMAKING] for PlayerId[1]");
        Match("AFK_CHECK");
        Sample.Found(log);
        return log.CheckId;
    }

    [Test]
    public void ChampionSelectForTheSameMatchConfirmsAndSurvivesTheGameStart()
    {
        var check = MatchFound();
        Assert.True(log.ServerConfirmedId == null);
        Match("CHAMPION_SELECT");
        Assert.Equal(check, log.ServerConfirmedId);
        Consume("Joining game server at Host[x] Port[1]");
        Assert.Equal(Phase.InProgress, log.Phase);
        Assert.Equal(check, log.ServerConfirmedId);
    }

    [Test]
    public void AfkReadyConfirmsEvenIfTheLobbyLineCameFirst()
    {
        Consume("Matchmaking Update[MATCHMAKING] for PlayerId[1]");
        Sample.Found(log);
        Match("AFK_CHECK");
        Match("AFK_CHECK", ready: true);
        Assert.Equal(log.CheckId, log.ServerConfirmedId);
        Assert.True(log.CheckId != null);
    }

    [Test]
    public void OtherMatchesOrInvalidPayloadsNeverConfirm()
    {
        MatchFound();
        Match("CHAMPION_SELECT", OtherContext);
        Match("MATCHMAKING");
        Match("CHAMPION_SELECT", "bad");
        Match("", raw: "{bad json}");
        Match("", raw: "{\"phaseName\": 5}");
        Match("AFK_CHECK", OtherContext, ready: true);
        Assert.True(log.ServerConfirmedId == null);
        Consume("Matchmaking Update[] for PlayerId[1]");
        Match("CHAMPION_SELECT");
        Assert.True(log.ServerConfirmedId == null);
    }

    [Test]
    public void NewConfirmationUsesItsOwnMatch()
    {
        var first = MatchFound();
        Match("CHAMPION_SELECT");
        Consume("Matchmaking Update[] for PlayerId[1]", 20);
        Consume("Matchmaking Update[MATCHMAKING] for PlayerId[1]", 30);
        Match("AFK_CHECK", OtherContext);
        Sample.Found(log, 31);
        var second = log.CheckId;
        Assert.False(first == second);
        Match("CHAMPION_SELECT");
        Assert.Equal(first, log.ServerConfirmedId);
        Match("CHAMPION_SELECT", OtherContext);
        Assert.Equal(second, log.ServerConfirmedId);
    }
}
