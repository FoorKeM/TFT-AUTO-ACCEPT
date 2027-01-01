using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TftAutoAccept;

/// <summary>Puerto y clave de la API local. ToString no muestra la clave.</summary>
internal sealed class Credentials
{
    public Credentials(int port, string password)
    {
        Port = port;
        Password = password;
    }

    public int Port { get; }

    public string Password { get; }

    public override string ToString() => $"Credentials({Port})";
}

internal interface IAuthProvider
{
    bool Connected { get; }

    string? Subject { get; }

    bool Connect(ICancelSignal cancelled);

    /// <summary>Servidor de TFT de la cuenta, o null si Riot Client todavía no lo tiene.</summary>
    string? GetServer(ICancelSignal cancelled);

    string GetToken(ICancelSignal cancelled);

    void Disconnect();
}

/// <summary>
/// Autorización OAuth de TFT obtenida del Riot Client local, solo en memoria.
///
/// No modifica la autorización primaria. El único POST posible solicita la
/// autorización del producto TFT cuando no existe; cada credencial local
/// permite un intento durante la vida del objeto, incluso tras Disconnect.
/// </summary>
internal sealed class RiotClientAuth : IAuthProvider
{
    public const string ClientId = "teamfighttactics-client";
    public const string AuthorizationPath = "/rso-auth/v1/authorization";
    public const string AuthorizationsPath = "/rso-auth/v2/authorizations";
    public const string TftAuthorizationPath = AuthorizationsPath + "/" + ClientId;
    public const string ServerPath = "/client-config/v2/config/lol.client_settings.league_edge.url";
    public const string CreationBody = "{\"clientId\":\"" + ClientId + "\",\"keepAlive\":false}";

    private const int MaxToken = 32768;
    private static readonly Regex Server = new(
        @"\Ahttps://(?<host>" + Identity.HostPattern + @")/?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Jwt = new(
        @"\A[A-Za-z0-9_-]+\.(?<payload>[A-Za-z0-9_-]+)\.[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);

    private readonly IHttpSession session;
    private readonly string lockfile;
    private readonly bool allowAuthorization;
    private readonly Func<double> clock;
    private readonly HashSet<(int, string)> creationAttempts = new();
    private Credentials? credentials;

    /// <param name="allowAuthorization">False impide el POST: diagnóstico de solo lectura.</param>
    public RiotClientAuth(IHttpSession? session = null, string? lockfile = null,
        bool allowAuthorization = true, Func<double>? clock = null)
    {
        this.session = session ?? new HttpsSession(local: true);
        // Riot Client guarda puerto y clave de su API local en este archivo
        // mientras está abierto. No hace falta leer otros procesos.
        this.lockfile = lockfile ?? DefaultLockfile();
        this.allowAuthorization = allowAuthorization;
        this.clock = clock ?? Clock.Unix;
    }

    public bool Connected => credentials != null;

    public string? Subject { get; private set; }

    public static string DefaultLockfile() =>
        Path.Combine(Folders.LocalData, "Riot Games", "Riot Client", "Config", "lockfile");

    /// <summary>Credenciales del lockfile (nombre:pid:puerto:clave:https), o null.</summary>
    public static Credentials? ReadLockfile(string path)
    {
        string contents;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            contents = reader.ReadToEnd();
        }
        catch (Exception error) when (SystemErrors.Matches(error))
        {
            return null;
        }
        return ParseLockfile(contents);
    }

    public static Credentials? ParseLockfile(string contents)
    {
        string[] parts = contents.Trim().Split(':');
        if (parts.Length != 5 || parts[4] != "https" || parts[3].Length == 0
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port is < 1 or > 65535)
            return null;
        return new Credentials(port, parts[3]);
    }

    public bool Connect(ICancelSignal cancelled)
    {
        cancelled.Check();
        credentials = ReadLockfile(lockfile);
        if (credentials == null)
            return false;
        try
        {
            if (ReadJson(AuthorizationPath, cancelled) is not Dictionary<string, object?> data)
                throw new ClientException(ErrorKind.Data);
            Subject = Identity.Require(data.Get("subject"));
        }
        catch (ClientException)
        {
            Disconnect();
            throw;
        }
        return true;
    }

    public void Disconnect()
    {
        Subject = null;
        credentials = null;
        session.Close();
    }

    /// <summary>
    /// Riot Client ya conoce el servidor de la región de la cuenta. Hasta TFT
    /// 19.1 se leía del registro del juego, que dejó de escribirlo.
    /// </summary>
    public string? GetServer(ICancelSignal cancelled)
    {
        HttpReply reply = Request("GET", ServerPath, cancelled, allowMissing: true);
        if (reply.Status == 404)
            return null;
        if (!Json.TryParse(reply.Body, out object? value) || value is not string url
            || Server.Match(url) is not { Success: true } match)
            throw new ClientException(ErrorKind.Data);
        return match.Groups["host"].Value;
    }

    /// <summary>Token actual; nunca uno guardado.</summary>
    public string GetToken(ICancelSignal cancelled)
    {
        cancelled.Check();
        if (!Connected && !Connect(cancelled))
            throw new ClientException(ErrorKind.Connection);
        string? token = ReadToken(cancelled);
        if (token != null)
            return token;
        if (!allowAuthorization || !creationAttempts.Add((credentials!.Port, credentials.Password)))
            throw new ClientException(ErrorKind.Auth);
        ClientException? timeout = null;
        try
        {
            Request("POST", AuthorizationsPath, cancelled, CreationBody);
        }
        catch (ClientException error) when (error.Kind == ErrorKind.Timeout)
        {
            timeout = error;
        }
        // Un timeout puede ocurrir después de crear la autorización. Consultar
        // antes de cualquier decisión; nunca repetir automáticamente el POST.
        return ReadToken(cancelled) ?? throw timeout ?? new ClientException(ErrorKind.Auth);
    }

    private HttpReply Request(string method, string path, ICancelSignal cancelled,
        string? body = null, bool allowMissing = false)
    {
        cancelled.Check();
        if (credentials == null)
            throw new ClientException(ErrorKind.Connection);
        string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("riot:" + credentials.Password));
        HttpReply reply = session.Send(method, $"https://127.0.0.1:{credentials.Port}{path}", "Basic " + basic, body);
        cancelled.Check();
        if (reply.Status is 401 or 403)
            throw new ClientException(ErrorKind.Auth, reply.Status);
        if (reply.Status is not (200 or 204) && !(allowMissing && reply.Status == 404))
            throw new ClientException(ErrorKind.Http, reply.Status);
        return reply;
    }

    private object? ReadJson(string path, ICancelSignal cancelled)
    {
        HttpReply reply = Request("GET", path, cancelled);
        return Json.TryParse(reply.Body, out object? value) ? value : throw new ClientException(ErrorKind.Data);
    }

    /// <summary>Token de TFT vigente, o null si todavía no hay autorización.</summary>
    private string? ReadToken(ICancelSignal cancelled)
    {
        HttpReply reply = Request("GET", TftAuthorizationPath, cancelled, allowMissing: true);
        if (reply.Status == 404)
            return null;
        if (!Json.TryParse(reply.Body, out object? value) || value is not Dictionary<string, object?> data
            || data.Get("type") is not string type)
            throw new ClientException(ErrorKind.Data);
        switch (type)
        {
            case "authorized":
                break;
            case "needs_authentication" or "needs_reauthentication" or "needs_reauthorization"
                or "unknown_authorization_response" or "refresh_failed":
                return null;
            default:
                throw new ClientException(ErrorKind.Data);
        }
        var authorization = data.Get("authorization") as Dictionary<string, object?>;
        var access = authorization?.Get("accessToken") as Dictionary<string, object?>;
        if (access?.Get("token") is not string token || token.Length > MaxToken)
            throw new ClientException(ErrorKind.Data);
        Validate(token);
        return token;
    }

    /// <summary>Exige un token de TFT, de la misma cuenta y sin vencer.</summary>
    private void Validate(string token)
    {
        Match match = Jwt.Match(token);
        if (!match.Success)
            throw new ClientException(ErrorKind.Data);
        string payload = match.Groups["payload"].Value.Replace('-', '+').Replace('_', '/');
        object? value;
        try
        {
            payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            value = Json.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
        }
        catch (FormatException)
        {
            throw new ClientException(ErrorKind.Data);
        }
        if (value is not Dictionary<string, object?> claims)
            throw new ClientException(ErrorKind.Data);
        if (claims.Get("cid") as string != ClientId || Identity.Require(claims.Get("sub")) != Subject
            || claims.Get("exp") is not double expires || expires <= clock())
            throw new ClientException(ErrorKind.Auth);
    }
}
