using System;
using System.Linq;

namespace TftAutoAccept.Tests;

internal sealed class TftBackendClientTests
{
    private const string Subject = Sample.Subject;
    private const string Other = Sample.Other;
    private const string Party = Sample.Party;
    private const string Root = "https://" + Sample.Host;
    private const string PlayerUrl = Root + "/parties-ledge/v1/players/" + Subject;
    private const string RestrictionsUrl = Root + "/parties-ledge/v1/parties/" + Party + "/restrictions";
    private const string NotFound = "{\"httpStatus\":400,\"errorCode\":\"PARTY_NOT_FOUND\"}";
    private const string Restrictions = "{\"availableQueueIds\":[],\"partyRestrictions\":[]}";
    private const string LolParty = "{\"partyId\":\"" + Other + "\",\"product\":\"lol\",\"players\":[{\"puuid\":\"" + Subject + "\"}]}";

    private static readonly string OwnPlayer = Player(Subject, CurrentParty());

    private readonly FakeSession session = new();
    private readonly CancelSignal signal = new();
    private Func<ICancelSignal, string> token = _ => "opaque-own-token";
    private Membership? membership;
    private TftBackendClient client;
    private int tokenReads;

    public TftBackendClientTests() => client = Create();

    private TftBackendClient Create() => new(Sample.Host, Subject, cancelled =>
    {
        tokenReads++;
        return token(cancelled);
    }, () => membership, () => session);

    private static string CurrentParty(string party = Party, string product = "tft",
        string players = "[{\"puuid\":\"" + Subject + "\"}]") =>
        $"{{\"partyId\":\"{party}\",\"product\":\"{product}\",\"players\":{players}}}";

    private static string Player(string subject, string currentParty) =>
        $"{{\"puuid\":\"{subject}\",\"currentParty\":{currentParty}}}";

    private static string Member(string subject = Subject, string party = Party, string product = "\"tft\"") =>
        $"{{\"puuid\":\"{subject}\",\"partyId\":\"{party}\",\"partyProduct\":{product}}}";

    private static string RsoPlayer(string currentParty, params string[] members) =>
        $"{{\"puuid\":\"{Subject}\",\"currentParty\":{currentParty},\"parties\":[{string.Join(",", members)}]}}";

    private void Accept(Func<bool>? beforePost = null) => client.Accept(signal, beforePost ?? (() => true));

    private void NeverPosts(ErrorKind kind, string body)
    {
        session.Clear();
        session.Reply(200, body);
        Assert.Fails(kind, () => Accept(), body);
        Assert.Sequence(new[] { "GET" }, session.Methods, body);
    }

    [Test]
    public void InvalidHostOrSubjectNeverConstructsASession()
    {
        foreach ((string host, string subject) in new[]
                 {
                     ("127.0.0.1", Subject), (Sample.Host + ".evil", Subject), (Root, Subject), (Sample.Host + ":443", Subject),
                     (Sample.Host + "/path", Subject), (Sample.Host + "\n", Subject), (Sample.Host, "../other"), (Sample.Host, ""),
                 })
            Assert.Fails(ErrorKind.Data, () => new TftBackendClient(host, subject, token, () => null,
                () => throw new AssertionException("Sesión creada")), host);
    }

    [Test]
    public void AcceptValidatesContextThenSendsTheExactBodyWithTheSameToken()
    {
        foreach (int status in new[] { 200, 204 })
        {
            session.Clear();
            tokenReads = 0;
            token = _ => "token-" + tokenReads;
            session.Reply(200, OwnPlayer).Reply(status, "no es JSON");
            Accept();
            Assert.Sequence(new[] { "GET " + PlayerUrl, "POST " + Root + "/team-builder-ledge/v3/indicateAfkReadiness" },
                session.Calls.Select(call => call.Method + " " + call.Url));
            Assert.Equal("{\"additionalInventoryJWT\":\"\",\"afkReady\":true,\"initialSpellIds\":[],"
                + "\"lastSelectedSkinIdByChampionId\":{},\"simplifiedInventoryJWT\":\"\"}", session.Calls[1].Body);
            Assert.True(session.Calls.All(call => call.Authorization == "Bearer token-1"));
        }
    }

    [Test]
    public void CancellationBeforeOrDuringReadsPreventsThePost()
    {
        token = cancelled =>
        {
            cancelled.Set();
            return "opaque";
        };
        Assert.Fails(ErrorKind.Cancelled, () => Accept());
        Assert.Fails(ErrorKind.Cancelled, () => Accept());
        Assert.Equal(0, session.Calls.Count);
        Assert.Equal(1, tokenReads);

        token = _ => "opaque";
        var late = new CancelSignal();
        session.Default = _ =>
        {
            late.Set();
            return new HttpReply(200, OwnPlayer);
        };
        Assert.Fails(ErrorKind.Cancelled, () => client.Accept(late, () => true));
        Assert.Sequence(new[] { "GET" }, session.Methods);
    }

    [Test]
    public void CancellationDuringThePostTakesPriorityOverItsResult()
    {
        foreach (bool fails in new[] { false, true })
        {
            session.Clear();
            var late = new CancelSignal();
            session.Default = call =>
            {
                if (call.Method == "GET")
                    return new HttpReply(200, OwnPlayer);
                late.Set();
                return fails ? throw new ClientException(ErrorKind.Timeout) : new HttpReply(204);
            };
            Assert.Fails(ErrorKind.Cancelled, () => client.Accept(late, () => true));
            Assert.Equal(2, session.Calls.Count);
        }
    }

    [Test]
    public void StatusesAndTransportErrorsAreClassified()
    {
        foreach ((int status, ErrorKind kind) in new[]
                 {
                     (401, ErrorKind.Auth), (403, ErrorKind.Auth), (404, ErrorKind.Data), (302, ErrorKind.Http),
                     (400, ErrorKind.Http), (500, ErrorKind.Http), (204, ErrorKind.Http),
                 })
        {
            session.Reply(status, "{\"errorCode\":\"OTHER\"}");
            Assert.Equal(status, Assert.Fails(kind, () => client.ReadPlayer(signal)).Status);
        }
        foreach (ErrorKind kind in new[] { ErrorKind.Timeout, ErrorKind.Connection, ErrorKind.Http })
        {
            session.Fail(kind);
            Assert.Fails(kind, () => client.ReadPlayer(signal));
        }
    }

    [Test]
    public void FailedPostIsNotRepeated()
    {
        session.Reply(200, OwnPlayer).Fail(ErrorKind.Timeout);
        Assert.Fails(ErrorKind.Timeout, () => Accept());
        Assert.Sequence(new[] { "GET", "POST" }, session.Methods);
    }

    [Test]
    public void ManualResponseDuringTheReadPreventsThePost()
    {
        foreach (string body in new[] { OwnPlayer, RsoPlayer(LolParty, Member()) })
        {
            session.Clear();
            bool pending = true;
            session.Default = _ =>
            {
                pending = false;
                return new HttpReply(200, body);
            };
            Assert.Fails(ErrorKind.Cancelled, () => Accept(() => pending));
            Assert.Sequence(new[] { "GET" }, session.Methods);
        }
    }

    [Test]
    public void WrongAccountOrGameNeverPosts()
    {
        NeverPosts(ErrorKind.Auth, Player(Other, CurrentParty()));
        NeverPosts(ErrorKind.Auth, Player(Subject, CurrentParty(product: "lol")));
        NeverPosts(ErrorKind.Auth, Player(Subject, CurrentParty(players: $"[{{\"puuid\":\"{Other}\"}}]")));
        NeverPosts(ErrorKind.Auth, RsoPlayer(LolParty, Member(party: Other, product: "\"lol\"")));
    }

    [Test]
    public void OwnTftMembershipIsEnoughDespiteALolOrMissingCurrentParty()
    {
        foreach (string current in new[] { LolParty, "null" })
        {
            session.Clear();
            session.Reply(200, RsoPlayer(current, Member(party: Other, product: "\"lol\""), Member())).Reply(204);
            Accept();
            Assert.Sequence(new[] { "GET", "POST" }, session.Methods);
        }
    }

    [Test]
    public void ForeignInvalidDuplicateOrOversizedMembershipsNeverPost()
    {
        string lol = Member(party: Other, product: "\"lol\"");
        NeverPosts(ErrorKind.Auth, RsoPlayer(LolParty, lol, Member(subject: Other)));
        NeverPosts(ErrorKind.Data, RsoPlayer(LolParty, lol, Member(subject: "bad")));
        NeverPosts(ErrorKind.Data, RsoPlayer(LolParty, lol, Member(party: "bad")));
        NeverPosts(ErrorKind.Data, RsoPlayer(LolParty, lol, Member(product: "null")));
        NeverPosts(ErrorKind.Data, RsoPlayer(LolParty, lol, Member(), Member()));
        NeverPosts(ErrorKind.Data, RsoPlayer(LolParty, Enumerable.Repeat(Member(), Identity.MaxMemberships + 1).ToArray()));
    }

    [Test]
    public void InvalidShapesNeverPost()
    {
        foreach (string body in new[]
                 {
                     "[]", "{}", "secret body", "", Player(Subject, "null"), Player(Subject, CurrentParty(party: "bad")),
                     Player(Subject, CurrentParty(players: "null")), Player(Subject, CurrentParty(players: "[]")),
                     Player(Subject, CurrentParty(players: "[\"bad\"]")), Player(Subject, CurrentParty(players: "[{\"name\":\"x\"}]")),
                     Player(Subject, CurrentParty(players: "[5]")),
                     Player(Subject, CurrentParty(players: $"[\"{Subject}\",\"{Subject}\"]")),
                 })
            NeverPosts(ErrorKind.Data, body);
    }

    [Test]
    public void UnsafeTokensNeverReachTheNetwork()
    {
        foreach (string? value in new[] { null, "", "secret\r\nheader", "a b", new string('x', 32769) })
        {
            token = _ => value!;
            Assert.Fails(ErrorKind.Auth, () => client.ReadPlayer(signal));
        }
        Assert.Equal(0, session.Calls.Count);
    }

    [Test]
    public void PartyNotFoundUsesTheOwnMembershipAndThenSkipsThePlayerRead()
    {
        membership = new Membership(Subject, Party);
        session.Reply(400, NotFound).Reply(200, Restrictions).Reply(204).Reply(200, Restrictions).Reply(204);
        Accept();
        Accept();
        Assert.Sequence(new[] { PlayerUrl, RestrictionsUrl, Root + TftBackendClient.AcceptPath, RestrictionsUrl, Root + TftBackendClient.AcceptPath },
            session.Calls.Select(call => call.Url));
    }

    [Test]
    public void FailedShortcutReturnsToThePlayerRead()
    {
        membership = new Membership(Subject, Party);
        session.Reply(400, NotFound).Reply(200, Restrictions).Reply(403).Reply(200, OwnPlayer);
        client.ReadPlayer(signal);
        Assert.Fails(ErrorKind.Auth, () => client.ReadPlayer(signal));
        Assert.False(client.PartyMissing);
        client.ReadPlayer(signal);
        Assert.Equal(PlayerUrl, session.Calls.Last().Url);
    }

    [Test]
    public void PartyNotFoundWithoutAValidMembershipNeverPosts()
    {
        foreach ((Membership? value, ErrorKind kind) in new[]
                 {
                     ((Membership?)null, ErrorKind.Http), (new Membership(Other, Party), ErrorKind.Auth),
                     (new Membership(Subject, "bad"), ErrorKind.Data),
                 })
        {
            session.Clear();
            client = Create();
            membership = value;
            session.Reply(400, NotFound);
            Assert.Fails(kind, () => Accept());
            Assert.Equal(1, session.Calls.Count);
        }
    }

    [Test]
    public void StaleMembershipOrInvalidRestrictionsNeverPost()
    {
        membership = new Membership(Subject, Party);
        foreach ((int status, string body, ErrorKind kind) in new[]
                 {
                     (400, NotFound, ErrorKind.Http), (403, "", ErrorKind.Auth), (200, "[]", ErrorKind.Data),
                     (200, "{\"other\":1}", ErrorKind.Data),
                 })
        {
            session.Clear();
            client = Create();
            session.Reply(400, NotFound).Reply(status, body);
            Assert.Fails(kind, () => Accept());
            Assert.Sequence(new[] { "GET", "GET" }, session.Methods);
        }
    }

    [Test]
    public void CloseIsIdempotentAndFinal()
    {
        session.Reply(200, OwnPlayer);
        client.ReadPlayer(signal);
        client.Close();
        client.Close();
        Assert.Equal(1, session.Closes);
        Assert.Fails(ErrorKind.Connection, () => client.ReadPlayer(signal));
    }
}
