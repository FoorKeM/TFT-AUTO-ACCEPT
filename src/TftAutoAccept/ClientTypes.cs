using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;

namespace TftAutoAccept;

internal static class App
{
    public const string Name = "TFT AUTO-ACCEPT";
}

internal enum ErrorKind
{
    Cancelled,
    Connection,
    Timeout,
    Auth,
    Http,
    Data,
    Discovery,
    Log,
    Unconfirmed,
    PartyMissing,
}

/// <summary>Error sanitizado: nunca incorpora credenciales ni respuestas completas.</summary>
internal sealed class ClientException : Exception
{
    public ClientException(ErrorKind kind, int? status = null)
        : base(status == null ? kind.ToString() : $"{kind} (HTTP {status})")
    {
        Kind = kind;
        Status = status;
    }

    public ErrorKind Kind { get; }

    public int? Status { get; }
}

/// <summary>Fallos de archivos, permisos o llamadas de Windows.</summary>
internal static class SystemErrors
{
    public static bool Matches(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException or Win32Exception;
}

/// <summary>Señal de cancelación con espera. Las pruebas la sustituyen por un reloj simulado.</summary>
internal interface ICancelSignal
{
    bool IsSet { get; }

    void Set();

    /// <summary>Espera la señal o el plazo. Devuelve true si se canceló.</summary>
    bool Wait(double seconds);
}

internal sealed class CancelSignal : ICancelSignal
{
    private readonly ManualResetEventSlim signal = new(false);

    public bool IsSet => signal.IsSet;

    public void Set() => signal.Set();

    public bool Wait(double seconds) => signal.Wait(TimeSpan.FromSeconds(Math.Max(0, seconds)));
}

internal static class CancelSignalExtensions
{
    public static void Check(this ICancelSignal cancelled)
    {
        if (cancelled.IsSet)
            throw new ClientException(ErrorKind.Cancelled);
    }
}

internal static class Clock
{
    private static readonly DateTime Epoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Segundos monotónicos, para plazos.</summary>
    public static double Monotonic() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

    /// <summary>Segundos Unix, para comparar con fechas externas.</summary>
    public static double Unix() => ToUnix(DateTime.UtcNow);

    public static double ToUnix(DateTime utc) => (utc - Epoch).TotalSeconds;
}

internal enum Phase
{
    None,
    Lobby,
    Matchmaking,
    ReadyCheck,
    InProgress,
    EndOfGame,
}

internal enum ReadyResponse
{
    None,
    Accepted,
    Declined,
}

/// <summary>Confirmación de partida vigente.</summary>
internal sealed class ReadyCheck
{
    public ReadyCheck(ReadyResponse response, double? timer = null)
    {
        Response = response;
        Timer = timer;
    }

    public ReadyResponse Response { get; }

    /// <summary>Segundos desde el aviso.</summary>
    public double? Timer { get; }

    public bool Pending => Response == ReadyResponse.None;
}

/// <summary>Espera cancelable de la partida o del arranque del cliente.</summary>
internal interface IPauseWait
{
    void Wait();

    void Cancel();

    void Close();
}

/// <summary>Cliente que consulta el estado del juego y envía la aceptación.</summary>
internal interface IGameClient
{
    bool Connected { get; }

    /// <summary>Motivo de la espera, para mostrarlo cuando Connect devuelve false.</summary>
    string PendingMessage { get; }

    /// <summary>Con el juego abierto se reintenta cada segundo.</summary>
    bool FastReconnect { get; }

    bool Connect(ICancelSignal cancelled);

    Phase GetPhase(ICancelSignal cancelled);

    ReadyCheck? GetReadyCheck(ICancelSignal cancelled);

    void Accept(ICancelSignal cancelled);

    /// <summary>True si el servidor confirmó la última aceptación enviada; null si no se sabe.</summary>
    bool? AcceptConfirmed();

    /// <summary>Espera de la partida en curso, o null si no hay partida.</summary>
    IPauseWait? PauseWait();

    /// <summary>Espera del arranque del cliente ausente, o null si no se puede vigilar.</summary>
    IPauseWait? ClientWait(double seconds);

    void Disconnect();

    void Close();
}

/// <summary>Membresía TFT propia: cuenta y party.</summary>
internal sealed class Membership
{
    public Membership(string subject, string party)
    {
        Subject = subject;
        Party = party;
    }

    public string Subject { get; }

    public string Party { get; }
}

internal static class Identity
{
    public const string HostPattern = @"[a-z0-9-]+\.lol\.sgp\.pvp\.net";
    public const string UuidPattern = "[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}";

    // Membresías del propio jugador por producto, no el roster de una partida.
    // El límite evita procesar una lista anómala.
    public const int MaxMemberships = 64;

    private static readonly Regex Uuid = new($@"\A{UuidPattern}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Host = new($@"\A{HostPattern}\z", RegexOptions.CultureInvariant);

    public static bool IsRiotHost(string? value) => value != null && Host.IsMatch(value);

    /// <summary>UUID en minúsculas, o null si el valor no es un UUID.</summary>
    public static string? Canonical(object? value) =>
        value is string text && Uuid.IsMatch(text) ? text.ToLowerInvariant() : null;

    /// <summary>UUID en minúsculas; lanza Data si el valor no es un UUID.</summary>
    public static string Require(object? value) =>
        Canonical(value) ?? throw new ClientException(ErrorKind.Data);

    /// <summary>
    /// Parties TFT de la lista de membresías propia. Lanza si la lista es
    /// anómala o contiene a otro jugador.
    /// </summary>
    public static List<string> TftParties(object? memberships, string subject)
    {
        if (memberships is not List<object?> list || list.Count > MaxMemberships)
            throw new ClientException(ErrorKind.Data);
        var seen = new HashSet<(string, string)>();
        var found = new List<string>();
        foreach (object? item in list)
        {
            if (item is not Dictionary<string, object?> member)
                throw new ClientException(ErrorKind.Data);
            if (Require(member.Get("puuid")) != subject)
                throw new ClientException(ErrorKind.Auth);
            string party = Require(member.Get("partyId"));
            if (member.Get("partyProduct") is not string { Length: > 0 } product || !seen.Add((product, party)))
                throw new ClientException(ErrorKind.Data);
            if (product == "tft")
                found.Add(party);
        }
        return found;
    }
}
