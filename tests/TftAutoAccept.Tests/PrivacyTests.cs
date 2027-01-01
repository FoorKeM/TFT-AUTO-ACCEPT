using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TftAutoAccept.Tests;

/// <summary>Informe de conexión con cuenta, servidor y tokens ficticios.</summary>
internal sealed class ConnectionCheckTests
{
    private readonly MemoryLog log = new(() => Sample.Base);
    private readonly FakeAuth auth = new();
    private readonly FakeBackend backend = new();
    private readonly FakeInfo info = new();
    private readonly Diagnostics.Report report = new();

    private string Check(double seconds = 5)
    {
        Sample.Found(log);
        var client = new StandaloneTftClient(log, info, () => 123, auth, (_, _, _, _) => backend);
        Diagnostics.CheckConnection(report, client, seconds);
        string contents = report.ToString();
        foreach (string secret in new[] { Sample.Subject, Sample.Host, "opaque-rso-token", "FAKE_SECRET" })
            Assert.False(contents.Contains(secret), "El informe contiene un dato privado");
        Assert.Equal(0, backend.Accepts);
        Assert.False(client.Connected || auth.Connected, "Conexión sin cerrar");
        return contents;
    }

    [Test]
    public void ConnectedReportContainsOnlyStates()
    {
        JsonNode(Check(), out Dictionary<string, string> values);
        Assert.Equal("true", values["ok"]);
        Assert.Equal("true", values["backend_ready"]);
        Assert.Equal("\"ReadyCheck\"", values["phase"]);
        Assert.Equal("\"connected\"", values["pending_reason"]);
    }

    [Test]
    public void MissingDataEndsAtTheDeadlineWithItsReason()
    {
        info.Value = null;
        JsonNode(Check(seconds: 0.3), out Dictionary<string, string> values);
        Assert.Equal("false", values["ok"]);
        Assert.Equal("\"metadata\"", values["pending_reason"]);
    }

    [Test]
    public void TransientErrorIsSanitizedAndRecovers()
    {
        int attempts = 0;
        auth.ConnectResult = () => ++attempts == 1 ? throw new ClientException(ErrorKind.Connection) : true;
        JsonNode(Check(), out Dictionary<string, string> values);
        Assert.Equal("true", values["ok"]);
        Assert.Equal("[\"Connection\"]", values["errors"]);
    }

    private static void JsonNode(string contents, out Dictionary<string, string> values)
    {
        Assert.True(Json.TryParse(contents, out _), "Informe no válido");
        values = Regex.Matches(contents, "^  \"(\\w+)\": (.*?),?$", RegexOptions.Multiline).Cast<Match>()
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value);
    }
}

internal sealed class PrivacyTests
{
    private static readonly Dictionary<string, Regex> Patterns = new()
    {
        ["jwt"] = new(@"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+"),
        ["private_key"] = new("-----BEGIN (?:RSA |EC |DSA |OPENSSH |ENCRYPTED )?PRIVATE KEY-----"),
        ["windows_user"] = new(@"(?i)\b[a-z]:[\\/]+Users[\\/]+[^\\/\s<>${}%\0]+"),
        ["unix_user"] = new(@"(?<![\w.:/])/(?:home|Users)/[^/\s<>${}%\0]+"),
        ["github_token"] = new(@"\bgh[pousr]_[A-Za-z0-9]{36,255}\b"),
        ["email"] = new(@"\b[\w.+-]+@[\w-]+\.(?:com|net|org|cl|es)\b"),
    };

    [Test]
    public void DetectorsRecognizeFictitiousExamples()
    {
        var examples = new Dictionary<string, string>
        {
            ["jwt"] = "eyJ0ZXN0Ijoib25seSJ9.eyJzdWIiOiJmaWN0aWNpbyJ9.fake-signature",
            ["private_key"] = "-----BEGIN PRIVATE KEY-----",
            ["windows_user"] = @"C:\Users\privacy-fixture\file.txt",
            ["unix_user"] = "/home/privacy-fixture/file.txt",
            ["github_token"] = "ghp_" + new string('A', 36),
            ["email"] = "privacy-fixture@example.com",
        };
        foreach (KeyValuePair<string, Regex> detector in Patterns)
            Assert.True(detector.Value.IsMatch(examples[detector.Key]), detector.Key);
        foreach (string generic in new[] { @"C:\Windows\System32", @"D:\Riot Games\lockfile", "https://example.invalid/home/docs", "¡Partida encontrada!" })
            Assert.False(Patterns.Values.Any(pattern => pattern.IsMatch(generic)), generic);
    }

    [Test]
    public void SourcesHaveNoCredentialsOrPersonalPaths()
    {
        string? root = AppDomain.CurrentDomain.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "Directory.Build.props")))
            root = Path.GetDirectoryName(root);
        Assert.True(root != null, "No se encontró el código fuente");
        string[] files = Directory.GetFiles(Path.Combine(root!, "src"), "*", SearchOption.AllDirectories);
        Assert.True(files.Length > 10);
        foreach (string file in files)
            AssertClean(Path.GetFileName(file), File.ReadAllText(file));
    }

    [Test]
    public void ExecutableHasNoCredentialsOrPersonalPaths()
    {
        byte[] contents = File.ReadAllBytes(typeof(App).Assembly.Location);
        Encoding ansi = Encoding.GetEncoding(1252);
        // Los literales de .NET van en UTF-16, con alineación par o impar.
        foreach (string text in new[]
                 {
                     ansi.GetString(contents), Encoding.Unicode.GetString(contents),
                     Encoding.Unicode.GetString(contents, 1, contents.Length - 1),
                 })
        {
            AssertClean("EXE", text);
            foreach (string personal in new[] { Environment.UserName, Environment.MachineName })
                Assert.False(personal.Length > 3 && text.IndexOf(personal, StringComparison.OrdinalIgnoreCase) >= 0,
                    "El EXE contiene un nombre de este equipo");
        }
    }

    private static void AssertClean(string source, string text)
    {
        // Mostrar solo ubicación y categoría: nunca la cadena detectada.
        foreach (KeyValuePair<string, Regex> detector in Patterns)
            Assert.False(detector.Value.IsMatch(text), $"{source}: {detector.Key}");
    }
}
