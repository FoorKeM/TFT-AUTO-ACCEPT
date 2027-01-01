using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace TftAutoAccept;

/// <summary>
/// Registro local con rotación. Solo recibe estados y tipos de error:
/// nunca tokens, identificadores de cuenta ni mensajes de excepciones.
/// </summary>
internal static class Log
{
    private const long MaxBytes = 1024 * 1024;
    private const int Backups = 2;

    private static readonly object Gate = new();
    private static string? path;

    /// <summary>Destino alternativo para las pruebas: (nivel, mensaje).</summary>
    internal static Action<string, string>? Sink;

    /// <summary>Abre el registro en la carpeta indicada. Lanza si no se puede escribir.</summary>
    public static void Open(string directory)
    {
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, App.Name + ".log");
        using (Append(file)) { }
        path = file;
    }

    public static void Close() => path = null;

    public static void Info(string message) => Write("INFO", message);

    public static void Warning(string message) => Write("WARNING", message);

    public static void Error(string message) => Write("ERROR", message);

    private static FileStream Append(string file) =>
        new(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

    private static void Write(string level, string message)
    {
        Sink?.Invoke(level, message);
        if (path == null)
            return;
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture);
        byte[] line = Encoding.UTF8.GetBytes($"{stamp} {level} {message}\n");
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && file.Length + line.Length > MaxBytes)
                    Rotate(path);
                using FileStream stream = Append(path);
                stream.Write(line, 0, line.Length);
            }
            catch (Exception error) when (SystemErrors.Matches(error))
            {
                // Un fallo del registro no debe detener la aceptación.
            }
        }
    }

    private static void Rotate(string file)
    {
        for (int index = Backups; index > 0; index--)
        {
            string source = index == 1 ? file : file + "." + (index - 1);
            string target = file + "." + index;
            if (!File.Exists(source))
                continue;
            File.Delete(target);
            File.Move(source, target);
        }
    }
}
