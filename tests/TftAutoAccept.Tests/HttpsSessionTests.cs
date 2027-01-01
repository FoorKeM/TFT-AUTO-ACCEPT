using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace TftAutoAccept.Tests;

/// <summary>Servidor HTTPS en 127.0.0.1 con certificado propio, solo para pruebas.</summary>
internal sealed class TlsServer : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 certificate;
    private readonly List<string> requests = new();
    private readonly Func<string, int, string?> respond;
    private int connections;

    /// <param name="respond">Recibe petición y número de orden; null corta la conexión sin responder.</param>
    public TlsServer(Func<string, int, string?> respond)
    {
        this.respond = respond;
        using RSA key = RSA.Create();
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        certificate = new X509Certificate2(created.Export(X509ContentType.Pfx));
        listener.Start();
        new Thread(Listen) { IsBackground = true }.Start();
    }

    /// <summary>Corta la conexión tras responder, sin avisar en los encabezados.</summary>
    public bool CloseAfterReply { get; set; }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public int Connections => Volatile.Read(ref connections);

    public List<string> Requests
    {
        get
        {
            lock (requests)
                return requests.ToList();
        }
    }

    public static string Reply(int status, string body = "{}", string headers = "") =>
        $"HTTP/1.1 {status} X\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{headers}\r\n{body}";

    private void Listen()
    {
        try
        {
            while (true)
            {
                TcpClient client = listener.AcceptTcpClient();
                Interlocked.Increment(ref connections);
                new Thread(() => Serve(client)) { IsBackground = true }.Start();
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Servidor detenido.
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = new SslStream(client.GetStream()))
            {
                stream.AuthenticateAsServer(certificate);
                while (ReadRequest(stream) is { } request)
                {
                    int order;
                    lock (requests)
                    {
                        requests.Add(request);
                        order = requests.Count;
                    }
                    string? reply = respond(request, order);
                    if (reply == null)
                        return;
                    byte[] bytes = Encoding.UTF8.GetBytes(reply);
                    stream.Write(bytes, 0, bytes.Length);
                    if (CloseAfterReply)
                        return;
                }
            }
        }
        catch (Exception error) when (error is IOException or AuthenticationException or ObjectDisposedException
            or SocketException)
        {
            // El cliente rechazó el certificado o cerró la conexión.
        }
    }

    private static string? ReadRequest(Stream stream)
    {
        var text = new StringBuilder();
        while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int value = stream.ReadByte();
            if (value < 0)
                return null;
            text.Append((char)value);
        }
        string? length = text.ToString().Split('\n').FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        for (int left = length == null ? 0 : int.Parse(length.Split(':')[1].Trim()); left > 0; left--)
            text.Append((char)stream.ReadByte());
        return text.ToString();
    }

    public void Dispose()
    {
        listener.Stop();
        certificate.Dispose();
    }
}

internal sealed class HttpsSessionTests
{
    [Test]
    public void SendsHeadersBodyAndReusesTheConnection()
    {
        using var server = new TlsServer((_, order) => TlsServer.Reply(200, "{\"n\":" + order + "}"));
        var session = new HttpsSession(local: true);
        string url = $"https://127.0.0.1:{server.Port}/path?x=1";
        Assert.Equal("{\"n\":1}", session.Send("GET", url, "Basic abc").Body);
        HttpReply reply = session.Send("POST", url, "Basic abc", "{\"a\":1}");
        Assert.Equal(200, reply.Status);
        Assert.Equal(1, server.Connections);
        string post = server.Requests[1];
        Assert.True(post.StartsWith("POST /path?x=1 HTTP/1.1\r\n", StringComparison.Ordinal));
        Assert.True(post.EndsWith("\r\n\r\n{\"a\":1}", StringComparison.Ordinal));
        foreach (string header in new[] { "Authorization: Basic abc", "Accept: application/json", "Content-Type: application/json" })
            Assert.True(post.Contains(header), header);
        Assert.False(post.Contains("Expect:"));
        session.Close();
        session.Send("GET", url, "Basic abc");
        Assert.Equal(2, server.Connections, "Close debe soltar la conexión");
        session.Close();
    }

    [Test]
    public void PostIsNeverRepeatedWhenTheServerDropsAReusedConnection()
    {
        using var server = new TlsServer((request, _) =>
            request.StartsWith("GET", StringComparison.Ordinal) ? TlsServer.Reply(200) : null);
        var session = new HttpsSession(local: true);
        string url = $"https://127.0.0.1:{server.Port}/";
        session.Send("GET", url, "x");
        Assert.Fails(ErrorKind.Connection, () => session.Send("POST", url, "x", "{}"));
        Thread.Sleep(300);
        Assert.Equal(1, server.Requests.Count(request => request.StartsWith("POST", StringComparison.Ordinal)));
        session.Close();
    }

    [Test]
    public void PostIsSentAtMostOnceAfterTheServerClosedTheIdleConnection()
    {
        using var server = new TlsServer((_, _) => TlsServer.Reply(200)) { CloseAfterReply = true };
        var session = new HttpsSession(local: true);
        string url = $"https://127.0.0.1:{server.Port}/";
        foreach (int pause in new[] { 0, 200 })
        {
            int before = server.Requests.Count;
            session.Send("GET", url, "x");
            Thread.Sleep(pause);
            try
            {
                Assert.Equal(200, session.Send("POST", url, "x", "{}").Status);
            }
            catch (ClientException error)
            {
                Assert.Equal(ErrorKind.Connection, error.Kind);
            }
            Thread.Sleep(200);
            Assert.True(server.Requests.Count - before <= 2, "POST repetido");
        }
        session.Close();
    }

    [Test]
    public void SlowServerIsATimeoutAndIsNotRepeated()
    {
        using var release = new ManualResetEventSlim(false);
        using var server = new TlsServer((_, _) =>
        {
            release.Wait(5000);
            return null;
        });
        var session = new HttpsSession(local: true, timeoutMilliseconds: 400);
        Assert.Fails(ErrorKind.Timeout, () => session.Send("POST", $"https://127.0.0.1:{server.Port}/", "x", "{}"));
        release.Set();
        Assert.Equal(1, server.Requests.Count);
        session.Close();
    }

    [Test]
    public void ErrorsAndRedirectsAreReturnedWithoutFollowingThem()
    {
        using var server = new TlsServer((_, order) => order switch
        {
            1 => TlsServer.Reply(302, "", "Location: https://127.0.0.1/other\r\n"),
            2 => TlsServer.Reply(400, "{\"errorCode\":\"PARTY_NOT_FOUND\"}"),
            _ => TlsServer.Reply(500, ""),
        });
        var session = new HttpsSession(local: true);
        string url = $"https://127.0.0.1:{server.Port}/";
        Assert.Equal(302, session.Send("GET", url, "x").Status);
        HttpReply reply = session.Send("GET", url, "x");
        Assert.Equal(400, reply.Status);
        Assert.Equal("{\"errorCode\":\"PARTY_NOT_FOUND\"}", reply.Body);
        Assert.Equal(500, session.Send("GET", url, "x").Status);
        Assert.Equal(3, server.Requests.Count);
        session.Close();
    }

    [Test]
    public void OversizedResponseIsRejected()
    {
        using var server = new TlsServer((_, _) => TlsServer.Reply(200, new string('x', HttpsSession.MaxBody + 1)));
        var session = new HttpsSession(local: true);
        Assert.Fails(ErrorKind.Http, () => session.Send("GET", $"https://127.0.0.1:{server.Port}/", "x"));
        session.Close();
    }

    [Test]
    public void RemoteSessionRejectsAnUntrustedCertificate()
    {
        using var server = new TlsServer((_, _) => TlsServer.Reply(200));
        var session = new HttpsSession(local: false);
        Assert.Fails(ErrorKind.Connection, () => session.Send("GET", $"https://localhost:{server.Port}/", "secret"));
        Assert.Equal(0, server.Requests.Count);
        session.Close();
    }

    [Test]
    public void OnlyHttpsAndOnlyTheLocalHostWithoutVerification()
    {
        foreach (string url in new[] { "http://127.0.0.1/", "https://example.invalid/", "https://localhost/", "file:///c:/x", "x" })
            Assert.Fails(ErrorKind.Http, () => new HttpsSession(local: true).Send("GET", url, "x"), url);
        foreach (string url in new[] { "http://example.invalid/", "https://127.0.0.1/" })
            Assert.Fails(ErrorKind.Http, () => new HttpsSession(local: false).Send("GET", url, "x"), url);
    }

    [Test]
    public void ClosedPortIsAConnectionError()
    {
        int port;
        using (var server = new TlsServer((_, _) => null))
            port = server.Port;
        ClientException error = Assert.Fails(ErrorKind.Connection,
            () => new HttpsSession(local: true, timeoutMilliseconds: 10000).Send("GET", $"https://127.0.0.1:{port}/", "secret"));
        Assert.False(error.ToString().Contains("secret"));
    }
}
