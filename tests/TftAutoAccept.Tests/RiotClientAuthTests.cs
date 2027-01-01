using System;
using System.IO;
using System.Linq;
using System.Text;

namespace TftAutoAccept.Tests;

internal sealed class RiotClientAuthTests : IDisposable
{
    private const string Subject = "11111111-1111-4111-8111-111111111111";
    private const string Secret = "UNIT_LOCAL_SECRET";
    private const string Root = "https://127.0.0.1:12345";

    private readonly TemporaryFolder folder = new();
    private readonly FakeSession session = new();
    private readonly CancelSignal signal = new();
    private RiotClientAuth auth;

    public RiotClientAuthTests()
    {
        WriteLockfile(12345, Secret);
        auth = Create();
    }

    public void Dispose() => folder.Dispose();

    private RiotClientAuth Create(bool allowAuthorization = true) =>
        new(session, folder.File("lockfile"), allowAuthorization, () => 1000);

    private void WriteLockfile(int port, string password) =>
        File.WriteAllText(folder.File("lockfile"), $"Riot Client:1:{port}:{password}:https");

    private static string Encode(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Jwt(string subject = Subject, string client = RiotClientAuth.ClientId, string expires = "2000") =>
        Encode("{\"alg\":\"RS256\"}") + "."
        + Encode($"{{\"sub\":\"{subject}\",\"cid\":\"{client}\",\"exp\":{expires}}}") + ".unit-test";

    private static string Authorized(string? token = null) =>
        $"{{\"type\":\"authorized\",\"authorization\":{{\"accessToken\":{{\"token\":\"{token ?? Jwt()}\"}}}}}}";

    private FakeSession Identified() => session.Reply(200, $"{{\"subject\":\"{Subject}\"}}");

    private int Posts => session.Methods.Count(method => method == "POST");

    [Test]
    public void ExistingAuthorizationIsReadWithoutPost()
    {
        Identified().Reply(200, Authorized());
        Assert.Equal(Jwt(), auth.GetToken(signal));
        Assert.Equal(Subject, auth.Subject);
        Assert.Sequence(new[] { Root + RiotClientAuth.AuthorizationPath, Root + RiotClientAuth.TftAuthorizationPath },
            session.Calls.Select(call => call.Url));
        string basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("riot:" + Secret));
        Assert.True(session.Calls.All(call => call.Method == "GET" && call.Body == null && call.Authorization == basic));
    }

    [Test]
    public void MissingAuthorizationIsCreatedOnceThenVerifiedByGet()
    {
        foreach ((int status, string body) in new[] { (404, ""), (200, "{\"type\":\"needs_authentication\"}") })
        {
            session.Clear();
            auth = Create();
            Identified().Reply(status, body).Reply(204).Reply(200, Authorized());
            Assert.Equal(Jwt(), auth.GetToken(signal));
            Assert.Sequence(new[] { "GET", "GET", "POST", "GET" }, session.Methods);
            Assert.Equal(Root + RiotClientAuth.AuthorizationsPath, session.Calls[2].Url);
            Assert.Equal("{\"clientId\":\"teamfighttactics-client\",\"keepAlive\":false}", session.Calls[2].Body);
        }
    }

    [Test]
    public void ReadOnlyModeNeverCreatesAnAuthorization()
    {
        foreach ((int status, string body) in new[] { (404, ""), (200, "{\"type\":\"needs_authentication\"}") })
        {
            auth = Create(allowAuthorization: false);
            Identified().Reply(status, body);
            Assert.Fails(ErrorKind.Auth, () => auth.GetToken(signal));
        }
        Assert.Equal(0, Posts);
    }

    [Test]
    public void TimeoutAfterCreateReadsTheAuthorizationFirst()
    {
        Identified().Reply(404).Fail(ErrorKind.Timeout).Reply(200, Authorized());
        Assert.Equal(Jwt(), auth.GetToken(signal));
        Assert.Sequence(new[] { "GET", "GET", "POST", "GET" }, session.Methods);
    }

    [Test]
    public void FailedCreationIsNotRepeatedAfterReactivation()
    {
        Identified().Reply(404).Fail(ErrorKind.Timeout).Reply(404);
        Assert.Fails(ErrorKind.Timeout, () => auth.GetToken(signal));
        auth.Disconnect();
        Identified().Reply(404);
        Assert.Fails(ErrorKind.Auth, () => auth.GetToken(new CancelSignal()));
        Assert.Equal(1, Posts);

        session.Clear();
        auth = Create();
        Identified().Reply(404).Fail(ErrorKind.Connection).Reply(200, Authorized());
        Assert.Fails(ErrorKind.Connection, () => auth.GetToken(signal));
        Assert.Equal(Jwt(), auth.GetToken(signal));
        Assert.Equal(1, Posts);
    }

    [Test]
    public void NewCredentialsAllowANewAttempt()
    {
        Identified().Reply(404).Reply(204).Reply(404);
        Assert.Fails(ErrorKind.Auth, () => auth.GetToken(signal));
        auth.Disconnect();
        WriteLockfile(54321, "ANOTHER_UNIT_SECRET");
        Identified().Reply(404).Reply(204).Reply(200, Authorized());
        Assert.Equal(Jwt(), auth.GetToken(signal));
        Assert.Equal(2, Posts);
    }

    [Test]
    public void TokenIsReadEveryTimeInsteadOfCached()
    {
        Identified().Reply(200, Authorized()).Reply(200, Authorized(Jwt(expires: "3000")));
        Assert.Equal(Jwt(), auth.GetToken(signal));
        Assert.Equal(Jwt(expires: "3000"), auth.GetToken(signal));
    }

    [Test]
    public void WrongClientAccountOrExpiredTokenIsRejected()
    {
        foreach (string token in new[]
                 {
                     Jwt(client: "riot-client"), Jwt(subject: Sample.Other), Jwt(expires: "1000"), Jwt(expires: "true"),
                     Jwt(expires: "\"2000\""),
                 })
        {
            auth = Create();
            Identified().Reply(200, Authorized(token));
            Assert.Fails(ErrorKind.Auth, () => auth.GetToken(signal));
        }
        Assert.Equal(0, Posts);
    }

    [Test]
    public void InvalidResponsesAreDataErrorsWithoutTheirContents()
    {
        foreach (string body in new[]
                 {
                     Authorized("UNIT_SECRET"), Authorized("a.b.c\\r\\nAuthorization: UNIT_SECRET"), Authorized(""),
                     Authorized("a.!!!.c"), Authorized(Encode("{}") + "." + Encode("[1]") + ".x"),
                     "{\"type\":\"authorized\"}", "{\"type\":\"UNIT_SECRET\"}", "{\"type\":5}", "[]", "UNIT_SECRET", "",
                 })
        {
            auth = Create();
            Identified().Reply(200, body);
            ClientException error = Assert.Fails(ErrorKind.Data, () => auth.GetToken(signal), body);
            Assert.False(error.ToString().Contains("UNIT_SECRET"));
        }
        Assert.Equal(0, Posts);
    }

    [Test]
    public void InvalidPrimarySubjectIsRejectedBeforeTheTokenLookup()
    {
        session.Reply(200, "{\"subject\":\"not-a-uuid\"}");
        Assert.Fails(ErrorKind.Data, () => auth.GetToken(signal));
        Assert.Equal(1, session.Calls.Count);
        Assert.False(auth.Connected);
        Assert.Equal(null, auth.Subject);
    }

    [Test]
    public void CancellationNeverCreatesAnAuthorization()
    {
        signal.Set();
        Assert.Fails(ErrorKind.Cancelled, () => auth.GetToken(signal));
        Assert.Equal(0, session.Calls.Count);
        var late = new CancelSignal();
        Identified();
        session.Default = _ =>
        {
            late.Set();
            return new HttpReply(404);
        };
        Assert.Fails(ErrorKind.Cancelled, () => auth.GetToken(late));
        Assert.Equal(0, Posts);
    }

    [Test]
    public void ServerComesFromRiotClientAndMustBeARiotHost()
    {
        Identified().Reply(200, $"\"https://{Sample.Host}\"").Reply(200, $"\"https://{Sample.Host}/\"").Reply(404);
        Assert.True(auth.Connect(signal));
        Assert.Equal(Sample.Host, auth.GetServer(signal));
        Assert.Equal(Sample.Host, auth.GetServer(signal));
        Assert.Equal(null, auth.GetServer(signal));
        Assert.Equal(Root + RiotClientAuth.ServerPath, session.Calls[1].Url);
        foreach (string body in new[]
                 {
                     $"\"http://{Sample.Host}\"", $"\"https://{Sample.Host}.evil.com\"", $"\"https://evil.com/{Sample.Host}\"",
                     $"\"https://user@{Sample.Host}\"", $"\"https://{Sample.Host}:444\"", $"\"https://{Sample.Host}\\n\"", "\"\"", "null", "{}", "",
                 })
        {
            session.Reply(200, body);
            Assert.Fails(ErrorKind.Data, () => auth.GetServer(signal), body);
        }
        Assert.Equal(0, Posts);
    }

    [Test]
    public void StatusesAreClassified()
    {
        foreach ((int status, ErrorKind kind) in new[] { (401, ErrorKind.Auth), (403, ErrorKind.Auth), (500, ErrorKind.Http), (302, ErrorKind.Http) })
        {
            session.Reply(status);
            Assert.Equal(status, Assert.Fails(kind, () => auth.Connect(signal)).Status);
            Assert.False(auth.Connected);
        }
    }

    [Test]
    public void MissingLockfileMakesNoRequest()
    {
        File.Delete(folder.File("lockfile"));
        Assert.False(auth.Connect(signal));
        Assert.Fails(ErrorKind.Connection, () => auth.GetToken(signal));
        Assert.Equal(0, session.Calls.Count);
    }

    [Test]
    public void LockfileIsReadWhileRiotClientKeepsItOpen()
    {
        using var open = new FileStream(folder.File("lockfile"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Assert.Equal(12345, RiotClientAuth.ReadLockfile(folder.File("lockfile"))!.Port);
    }

    [Test]
    public void LockfileIsValidated()
    {
        Credentials valid = RiotClientAuth.ParseLockfile("Riot Client:1:123:AAA:https\n")!;
        Assert.Equal((123, "AAA"), (valid.Port, valid.Password));
        foreach (string contents in new[]
                 {
                     "Riot Client:1:70000:AAA:https", "Riot Client:1:0:AAA:https", "Riot Client:1:-5:AAA:https",
                     "Riot Client:1:123:AAA:http", "Riot Client:1:123::https", "incomplete", "",
                 })
            Assert.True(RiotClientAuth.ParseLockfile(contents) == null, contents);
    }

    [Test]
    public void CredentialsTextHidesThePassword() =>
        Assert.False(new Credentials(1, Secret).ToString().Contains(Secret));
}
