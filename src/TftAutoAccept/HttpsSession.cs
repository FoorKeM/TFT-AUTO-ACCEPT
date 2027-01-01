using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TftAutoAccept;

internal sealed class HttpReply
{
    public HttpReply(int status, string body = "")
    {
        Status = status;
        Body = body;
    }

    public int Status { get; }

    public string Body { get; }
}

internal interface IHttpSession
{
    /// <summary>
    /// Una petición HTTPS. Cualquier código HTTP devuelve una respuesta; los
    /// fallos de transporte lanzan Timeout, Connection o Http.
    /// </summary>
    HttpReply Send(string method, string url, string authorization, string? json = null);

    /// <summary>Libera las conexiones; la sesión se puede reutilizar.</summary>
    void Close();
}

/// <summary>
/// HTTPS mínimo sobre .NET Framework: sin proxies, sin redirecciones, con
/// respuestas acotadas y sin repetir un POST.
/// </summary>
internal sealed class HttpsSession : IHttpSession
{
    public const int MaxBody = 1024 * 1024; // Las respuestas útiles ocupan unos pocos KB.
    private const string LocalHost = "127.0.0.1";

    private readonly bool local;
    private readonly int timeout;
    private readonly string group = Guid.NewGuid().ToString("N");
    private readonly HashSet<ServicePoint> points = new();

    /// <param name="local">
    /// True para la API de Riot Client, que usa un certificado propio. Esa
    /// sesión solo admite 127.0.0.1; las demás siempre verifican TLS.
    /// </param>
    /// <param name="timeoutMilliseconds">Plazo para conectar y recibir la respuesta.</param>
    public HttpsSession(bool local, int timeoutMilliseconds = 3000)
    {
        this.local = local;
        timeout = timeoutMilliseconds;
    }

    public HttpReply Send(string method, string url, string authorization, string? json = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? address) || address.Scheme != Uri.UriSchemeHttps
            || local != (address.Host == LocalHost))
            throw new ClientException(ErrorKind.Http);
        try
        {
            HttpWebRequest request = Create(method, address, authorization);
            if (json != null)
                WriteBody(request, json);
            return Read(request);
        }
        catch (WebException error)
        {
            throw new ClientException(IsTimeout(error) ? ErrorKind.Timeout : ErrorKind.Connection);
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            throw new ClientException(IsTimeout(error) ? ErrorKind.Timeout : ErrorKind.Connection);
        }
        catch (Exception error) when (error is ProtocolViolationException or ArgumentException
            or InvalidOperationException or NotSupportedException)
        {
            throw new ClientException(ErrorKind.Http);
        }
    }

    private HttpWebRequest Create(string method, Uri address, string authorization)
    {
        HttpWebRequest request = WebRequest.CreateHttp(address);
        request.Method = method;
        request.Accept = "application/json";
        request.Headers[HttpRequestHeader.Authorization] = authorization;
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        request.Timeout = timeout;
        request.ReadWriteTimeout = timeout;
        request.ConnectionGroupName = group;
        if (local)
            request.ServerCertificateValidationCallback = (_, _, _, _) => true;
        ServicePoint point = request.ServicePoint;
        point.Expect100Continue = false;
        point.UseNagleAlgorithm = false;
        points.Add(point);
        return request;
    }

    private static void WriteBody(HttpWebRequest request, string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        request.ContentType = "application/json";
        request.ContentLength = body.Length;
        // Con el cuerpo en memoria, .NET puede reenviar por su cuenta un POST si
        // falla una conexión reutilizada. Sin él no tiene qué repetir.
        request.AllowWriteStreamBuffering = false;
        using Stream stream = request.GetRequestStream();
        stream.Write(body, 0, body.Length);
    }

    private static HttpReply Read(HttpWebRequest request)
    {
        HttpWebResponse response;
        try
        {
            response = (HttpWebResponse)request.GetResponse();
        }
        catch (WebException error) when (error.Response is HttpWebResponse failed)
        {
            response = failed; // 4xx y 5xx también son respuestas.
        }
        using (response)
        using (Stream stream = response.GetResponseStream())
        using (var body = new MemoryStream())
        {
            var block = new byte[8192];
            int count;
            while ((count = stream.Read(block, 0, block.Length)) > 0)
            {
                body.Write(block, 0, count);
                if (body.Length > MaxBody)
                {
                    request.Abort();
                    throw new ClientException(ErrorKind.Http);
                }
            }
            return new HttpReply((int)response.StatusCode,
                Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length));
        }
    }

    private static bool IsTimeout(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is WebException { Status: WebExceptionStatus.Timeout }
                or SocketException { SocketErrorCode: SocketError.TimedOut })
                return true;
        }
        return false;
    }

    public void Close()
    {
        foreach (ServicePoint point in points)
            point.CloseConnectionGroup(group);
        points.Clear();
    }
}
