using System;
using System.Collections.Generic;
using System.Linq;

namespace TftAutoAccept;

internal interface IBackend
{
    void ReadPlayer(ICancelSignal cancelled);

    /// <param name="beforePost">Última comprobación; si devuelve false no se envía nada.</param>
    void Accept(ICancelSignal cancelled, Func<bool> beforePost);

    void Close();
}

/// <summary>
/// Servidor de TFT mediante un proveedor de token propio del juego. La
/// obtención de la autorización, la confirmación pendiente y la deduplicación
/// son responsabilidades de StandaloneTftClient.
/// </summary>
internal sealed class TftBackendClient : IBackend
{
    public const string AcceptPath = "/team-builder-ledge/v3/indicateAfkReadiness";
    public const string AcceptBody =
        "{\"additionalInventoryJWT\":\"\",\"afkReady\":true,\"initialSpellIds\":[],"
        + "\"lastSelectedSkinIdByChampionId\":{},\"simplifiedInventoryJWT\":\"\"}";

    private const int MaxToken = 32768;

    private readonly string host;
    private readonly string subject;
    private readonly Func<ICancelSignal, string> tokenProvider;
    private readonly Func<Membership?> membershipProvider;
    private readonly IHttpSession session;
    private bool closed;

    /// <param name="membershipProvider">Party TFT propia según el registro del juego, o null.</param>
    public TftBackendClient(string host, string subject, Func<ICancelSignal, string> tokenProvider,
        Func<Membership?> membershipProvider, Func<IHttpSession>? sessionFactory = null)
    {
        // Validar antes de construir una sesión o tocar la red.
        if (!Identity.IsRiotHost(host))
            throw new ClientException(ErrorKind.Data);
        this.subject = Identity.Require(subject);
        this.host = host;
        this.tokenProvider = tokenProvider;
        this.membershipProvider = membershipProvider;
        session = sessionFactory == null ? new HttpsSession(local: false) : sessionFactory();
    }

    /// <summary>El GET del jugador ya respondió PARTY_NOT_FOUND con esta conexión.</summary>
    public bool PartyMissing { get; private set; }

    public void ReadPlayer(ICancelSignal cancelled) => VerifyPlayer(Token(cancelled), cancelled);

    public void Accept(ICancelSignal cancelled, Func<bool> beforePost)
    {
        string token = Token(cancelled);
        // Un mismo token debe acreditar la cuenta y el contexto TFT antes del envío.
        VerifyPlayer(token, cancelled);
        if (!beforePost())
            throw new ClientException(ErrorKind.Cancelled);
        Request("POST", AcceptPath, token, cancelled, AcceptBody);
    }

    public void Close()
    {
        if (closed)
            return;
        closed = true;
        session.Close();
    }

    private string Token(ICancelSignal cancelled)
    {
        cancelled.Check();
        if (closed)
            throw new ClientException(ErrorKind.Connection);
        string? token = tokenProvider(cancelled);
        cancelled.Check();
        if (string.IsNullOrEmpty(token) || token!.Length > MaxToken || token.Any(char.IsWhiteSpace))
            throw new ClientException(ErrorKind.Auth);
        return token;
    }

    private HttpReply Request(string method, string path, string token, ICancelSignal cancelled, string? body = null)
    {
        cancelled.Check();
        if (closed)
            throw new ClientException(ErrorKind.Connection);
        HttpReply reply;
        try
        {
            reply = session.Send(method, "https://" + host + path, "Bearer " + token, body);
        }
        catch (ClientException)
        {
            cancelled.Check(); // La cancelación tiene prioridad sobre el fallo.
            throw;
        }
        cancelled.Check();
        bool reading = method == "GET";
        int status = reply.Status;
        if (status == 200 || (status == 204 && !reading))
            return reply;
        if (status is 401 or 403)
            throw new ClientException(ErrorKind.Auth, status);
        if (reading && status == 404)
            throw new ClientException(ErrorKind.Data, status);
        if (reading && status == 400 && Json.TryParse(reply.Body, out object? value)
            && (value as Dictionary<string, object?>)?.Get("errorCode") as string == "PARTY_NOT_FOUND")
            throw new ClientException(ErrorKind.PartyMissing, status);
        throw new ClientException(ErrorKind.Http, status);
    }

    private static Dictionary<string, object?> ParseObject(HttpReply reply) =>
        Json.TryParse(reply.Body, out object? value) && value is Dictionary<string, object?> data
            ? data
            : throw new ClientException(ErrorKind.Data);

    private void VerifyPlayer(string token, ICancelSignal cancelled)
    {
        if (PartyMissing)
        {
            // Evitar repetir un GET que ya se sabe que falla.
            try
            {
                VerifyMembership(token, cancelled);
            }
            catch (ClientException)
            {
                PartyMissing = false;
                throw;
            }
            return;
        }
        Dictionary<string, object?> player;
        try
        {
            player = ParseObject(Request("GET", "/parties-ledge/v1/players/" + subject, token, cancelled));
        }
        catch (ClientException error) when (error.Kind == ErrorKind.PartyMissing)
        {
            PartyMissing = true;
            VerifyMembership(token, cancelled);
            return;
        }
        if (Identity.Require(player.Get("puuid")) != subject)
            throw new ClientException(ErrorKind.Auth);
        // Con RSO, currentParty puede seleccionar LoL aunque la cuenta tenga
        // una membresía TFT activa. Validar esa membresía sin presentar la
        // party de LoL como si fuera la de TFT.
        if (player.TryGetValue("parties", out object? parties) && Identity.TftParties(parties, subject).Count > 0)
            return;
        VerifyCurrentParty(player.Get("currentParty"));
    }

    /// <summary>
    /// Compatibilidad con respuestas que acreditan TFT en currentParty. Exige
    /// product=tft y presencia propia.
    /// </summary>
    private void VerifyCurrentParty(object? value)
    {
        if (value is not Dictionary<string, object?> party)
            throw new ClientException(ErrorKind.Data);
        Identity.Require(party.Get("partyId"));
        if (party.Get("product") as string != "tft")
            throw new ClientException(ErrorKind.Auth);
        if (party.Get("players") is not List<object?> { Count: > 0 } members)
            throw new ClientException(ErrorKind.Data);
        var identities = new HashSet<string>();
        foreach (object? item in members)
        {
            object? identity = item;
            if (item is Dictionary<string, object?> member)
            {
                string? key = new[] { "puuid", "playerId", "id" }.FirstOrDefault(member.ContainsKey);
                identity = key == null ? null : member[key];
            }
            if (!identities.Add(Identity.Require(identity)))
                throw new ClientException(ErrorKind.Data);
        }
        if (!identities.Contains(subject))
            throw new ClientException(ErrorKind.Auth);
    }

    /// <summary>
    /// Con el cliente nuevo el GET del jugador puede dar PARTY_NOT_FOUND aunque
    /// haya party TFT. Se usa la party del registro y se comprueba con el
    /// mismo token.
    /// </summary>
    private void VerifyMembership(string token, ICancelSignal cancelled)
    {
        Membership? membership = membershipProvider();
        if (membership == null)
            throw new ClientException(ErrorKind.Http, 400);
        if (Identity.Require(membership.Subject) != subject)
            throw new ClientException(ErrorKind.Auth);
        string party = Identity.Require(membership.Party);
        Dictionary<string, object?> restrictions;
        try
        {
            restrictions = ParseObject(Request("GET", $"/parties-ledge/v1/parties/{party}/restrictions", token, cancelled));
        }
        catch (ClientException error) when (error.Kind == ErrorKind.PartyMissing)
        {
            throw new ClientException(ErrorKind.Http, 400);
        }
        if (!restrictions.ContainsKey("availableQueueIds"))
            throw new ClientException(ErrorKind.Data);
    }
}
