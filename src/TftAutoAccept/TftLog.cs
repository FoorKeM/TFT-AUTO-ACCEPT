using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TftAutoAccept;

/// <summary>Separa líneas UTF-8 de bloques sucesivos sin copiar las completas.</summary>
internal sealed class LineSplitter
{
    private const int MaxPartial = 65536;

    private readonly MemoryStream partial = new();

    public delegate void LineHandler(byte[] buffer, int start, int length);

    public void Clear()
    {
        partial.SetLength(0);
        partial.Capacity = 0;
    }

    public void Feed(byte[] block, int count, LineHandler handle)
    {
        int start = 0;
        int end;
        while ((end = Array.IndexOf(block, (byte)'\n', start, count - start)) >= 0)
        {
            if (partial.Length == 0)
            {
                handle(block, start, end - start);
            }
            else
            {
                partial.Write(block, start, end - start);
                handle(partial.GetBuffer(), 0, (int)partial.Length);
                Clear();
            }
            start = end + 1;
        }
        partial.Write(block, start, count - start);
        if (partial.Length > MaxPartial)
            Clear(); // No acumular respuestas JSON enormes.
    }

    public static string Decode(byte[] buffer, int start, int length) =>
        Encoding.UTF8.GetString(buffer, start, length).TrimEnd('\r');

    public static bool Contains(byte[] buffer, int start, int length, byte[] marker)
    {
        int last = start + length - marker.Length;
        while (start <= last)
        {
            start = Array.IndexOf(buffer, marker[0], start, last - start + 1);
            if (start < 0)
                return false;
            int index = 1;
            while (index < marker.Length && buffer[start + index] == marker[index])
                index++;
            if (index == marker.Length)
                return true;
            start++;
        }
        return false;
    }
}

/// <summary>
/// Estado del cliente TFT independiente a partir de su registro local.
///
/// No interpreta chat ni datos de la partida. Solo admite eventos del
/// subsistema de lobby y lee los bytes nuevos; las líneas completas no se
/// guardan ni se registran.
/// </summary>
internal class TftLog
{
    public const double ReadyMaxAge = 10.0;
    private const int MaxBootstrapBytes = 16 * 1024 * 1024;
    private const int MaxPayloadLine = 256 * 1024;
    private const int BlockSize = 65536;

    private const string Prefix = @"\A\[[0-9.:-]+\]\[\s*[0-9]+\]";
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    private static readonly byte[] LobbyMarker = Encoding.ASCII.GetBytes("TFTLobbySubsystem_");
    private static readonly byte[] PartyMarker = Encoding.ASCII.GetBytes("resource 'parties/v1/notifications/tft'");
    private static readonly byte[] MatchMarker = Encoding.ASCII.GetBytes("resource 'teambuilder/v1/tbdGameDtoV1/tft'");

    private static readonly Regex LobbyEvent = new(
        @"\A\[(?<time>[0-9]{4}\.[0-9]{2}\.[0-9]{2}-[0-9]{2}\.[0-9]{2}\.[0-9]{2}:[0-9]{3})\]\[\s*[0-9]+\]"
        + @"TFT: \[(?:Standalone|Client)\] TFTLobbySubsystem_[0-9]+: (?<message>.*)\z", Options);

    // Mensaje RMS de parties: de aquí sale la party TFT propia.
    private static readonly Regex PartyEvent = new(
        Prefix + @"RGIOPRms: Received RMS message ID '[^']*' for resource "
        + @"'parties/v1/notifications/tft' service 'Parties' payload '(?<payload>\{.*\})'\z", Options);

    // Mensaje RMS de matchmaking: afkReady o CHAMPION_SELECT con el mismo
    // contextId indica que el servidor registró la aceptación.
    private static readonly Regex MatchEvent = new(
        Prefix + @"RGIOPRms: Received RMS message ID '[^']*' for resource "
        + @"'teambuilder/v1/tbdGameDtoV1/tft' service 'teambuilder' payload '(?<payload>\{.*\})'\z", Options);

    private static readonly Regex LobbyState = new(
        @"\AEntering LobbyState\[ETFTLobbyState::(?<state>[A-Za-z]+)\]\z", Options);

    private static readonly Regex MatchmakingUpdate = new(
        @"\AMatchmaking Update\[(?<state>MATCHMAKING|AFK_CHECK|)\] for PlayerId\[[0-9]+\]\z", Options);

    private readonly Func<double> clock;
    private readonly LineSplitter lines = new();
    private readonly byte[] block = new byte[BlockSize];
    private (uint, ulong)? identity;
    private int generation;
    private double? foundAt;
    private string? afkContext;
    private string? checkContext;

    public TftLog(string path, Func<double>? clock = null)
    {
        FilePath = path;
        this.clock = clock ?? Clock.Unix;
    }

    public string FilePath { get; }

    public long Offset { get; private set; }

    public Phase Phase { get; internal set; }

    public ReadyResponse Response { get; internal set; }

    /// <summary>Identidad de la confirmación vigente: archivo y momento del aviso.</summary>
    public (int, double)? CheckId { get; private set; }

    // Estos dos no se borran en Reset; solo al cambiar de archivo.
    public (int, double)? ServerConfirmedId { get; internal set; }

    public Membership? Membership { get; internal set; }

    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);

    public void Reset()
    {
        Phase = Phase.None;
        CheckId = null;
        foundAt = null;
        Response = ReadyResponse.None;
    }

    /// <summary>Lee los bytes nuevos. Lanza errores de archivo de Windows.</summary>
    public virtual void Poll(ICancelSignal? cancelled = null)
    {
        using FileStream stream = OpenShared(FilePath);
        (uint, ulong) current = Native.FileIdentity(stream.SafeFileHandle);
        long size = stream.Length;
        if (identity != current || size < Offset)
        {
            Reset();
            Membership = null;
            afkContext = checkContext = null;
            ServerConfirmedId = null;
            generation++;
            identity = current;
            // Inicializar desde una cola acotada. Una primera línea incompleta
            // no puede satisfacer la expresión de evento anclada al comienzo.
            Offset = Math.Max(0, size - MaxBootstrapBytes);
            lines.Clear();
        }
        stream.Seek(Offset, SeekOrigin.Begin);
        while (cancelled is not { IsSet: true })
        {
            int count = stream.Read(block, 0, block.Length);
            if (count == 0)
                return;
            Offset += count;
            lines.Feed(block, count, Dispatch);
        }
    }

    private void Dispatch(byte[] buffer, int start, int length)
    {
        if (LineSplitter.Contains(buffer, start, length, LobbyMarker))
            ConsumeLobby(LineSplitter.Decode(buffer, start, length));
        else if (LineSplitter.Contains(buffer, start, length, PartyMarker))
            ConsumeParty(LineSplitter.Decode(buffer, start, length));
        else if (LineSplitter.Contains(buffer, start, length, MatchMarker))
            ConsumeMatch(LineSplitter.Decode(buffer, start, length));
    }

    public void ConsumeLobby(string line)
    {
        Match match = LobbyEvent.Match(line);
        if (!match.Success || !DateTime.TryParseExact(match.Groups["time"].Value, "yyyy.MM.dd-HH.mm.ss:fff",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTime time))
            return;
        string message = match.Groups["message"].Value;
        Match update = MatchmakingUpdate.Match(message);
        if (update.Success)
        {
            switch (update.Groups["state"].Value)
            {
                case "MATCHMAKING":
                    Enter(Phase.Matchmaking);
                    break;
                case "AFK_CHECK":
                    Found(Clock.ToUnix(time));
                    break;
                default:
                    if (Phase is Phase.ReadyCheck or Phase.Matchmaking)
                        Enter(Phase.Lobby);
                    break;
            }
            return;
        }
        Match state = LobbyState.Match(message);
        if (state.Success)
            Enter(ToPhase(state.Groups["state"].Value));
        else if (message.StartsWith("Joining game server at Host[", StringComparison.Ordinal))
            Enter(Phase.InProgress);
        else if (message == "Match found, showing AFK Check Modal")
            Found(Clock.ToUnix(time));
        else if (Phase == Phase.ReadyCheck && message == "Accepted match")
            Response = ReadyResponse.Accepted;
        else if (Phase == Phase.ReadyCheck && message is "Declined match" or "Rejected match")
            Response = ReadyResponse.Declined;
    }

    private static Phase ToPhase(string state) => state switch
    {
        "Frontend" or "SoloMode" or "PartyMode" => Phase.Lobby,
        "Matchmaking" => Phase.Matchmaking,
        "InGame" => Phase.InProgress,
        "EndOfGameInterstitial" or "EndOfGameSummary" => Phase.EndOfGame,
        _ => Phase.None,
    };

    private void Enter(Phase phase)
    {
        Reset();
        Phase = phase;
    }

    private void Found(double stamp)
    {
        if (Phase == Phase.InProgress)
            return;
        // Varias líneas anuncian el mismo aviso: conservar la primera.
        if (Phase == Phase.ReadyCheck && foundAt != null && stamp - foundAt <= ReadyMaxAge)
            return;
        Phase = Phase.ReadyCheck;
        Response = ReadyResponse.None;
        foundAt = stamp;
        CheckId = (generation, stamp);
        checkContext = afkContext;
    }

    private static Dictionary<string, object?>? Payload(Match match) =>
        Json.TryParse(match.Groups["payload"].Value, out object? value) ? value as Dictionary<string, object?> : null;

    public void ConsumeMatch(string line)
    {
        if (line.Length > MaxPayloadLine)
            return;
        Match match = MatchEvent.Match(line);
        if (!match.Success || Payload(match) is not { } payload
            || Identity.Canonical(payload.Get("contextId")) is not { } context)
            return;
        switch (payload.Get("phaseName") as string)
        {
            case "AFK_CHECK":
                if ((payload.Get("afkCheckState") as Dictionary<string, object?>)?.Get("afkReady") is true)
                {
                    ConfirmedByServer(context);
                    break;
                }
                // Puede llegar antes o después de la línea del lobby.
                afkContext = context;
                if (Phase == Phase.ReadyCheck && Response == ReadyResponse.None)
                    checkContext = context;
                break;
            case "CHAMPION_SELECT":
                ConfirmedByServer(context);
                break;
        }
    }

    private void ConfirmedByServer(string context)
    {
        if (Phase == Phase.ReadyCheck && CheckId != null && context == checkContext)
            ServerConfirmedId = CheckId;
    }

    public void ConsumeParty(string line)
    {
        if (line.Length > MaxPayloadLine)
        {
            Membership = null;
            return;
        }
        Match match = PartyEvent.Match(line);
        if (match.Success)
            Membership = OwnMembership(Payload(match));
    }

    /// <summary>Party TFT propia, o null si hay dudas.</summary>
    private static Membership? OwnMembership(Dictionary<string, object?>? payload)
    {
        if (payload?.Get("player") is not Dictionary<string, object?> player
            || Identity.Canonical(player.Get("puuid")) is not { } own)
            return null;
        List<string> found;
        try
        {
            found = Identity.TftParties(player.Get("parties"), own);
        }
        catch (ClientException)
        {
            return null;
        }
        if (found.Count != 1)
            return null;
        if (player.Get("currentParty") is Dictionary<string, object?> current
            && current.Get("product") as string == "tft"
            && Identity.Canonical(current.Get("partyId")) != found[0])
            return null;
        return new Membership(own, found[0]);
    }

    /// <summary>Confirmación vigente, o null si no hay o ya caducó.</summary>
    public ReadyCheck? Ready()
    {
        if (Phase != Phase.ReadyCheck || foundAt == null)
            return null;
        double age = clock() - foundAt.Value;
        return age is >= 0 and < ReadyMaxAge ? new ReadyCheck(Response, age) : null;
    }
}
