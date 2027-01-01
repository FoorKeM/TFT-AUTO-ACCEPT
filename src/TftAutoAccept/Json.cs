using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TftAutoAccept;

/// <summary>
/// Lector JSON estricto. Devuelve Dictionary, List, string, double, bool o null.
/// Evita cargar System.Web o System.Runtime.Serialization para unas pocas respuestas.
/// </summary>
internal sealed class Json
{
    private const int MaxDepth = 64;

    private readonly string text;
    private int position;

    private Json(string text) => this.text = text;

    /// <summary>Lanza FormatException, sin incluir el contenido, si el texto no es JSON.</summary>
    public static object? Parse(string text)
    {
        var reader = new Json(text);
        object? value = reader.Value(0);
        reader.Space();
        if (reader.position != text.Length)
            throw Invalid();
        return value;
    }

    public static bool TryParse(string text, out object? value)
    {
        try
        {
            value = Parse(text);
            return true;
        }
        catch (FormatException)
        {
            value = null;
            return false;
        }
    }

    private static FormatException Invalid() => new("JSON no válido");

    private char Peek => position < text.Length ? text[position] : '\0';

    private void Space()
    {
        while (position < text.Length && text[position] is ' ' or '\t' or '\r' or '\n')
            position++;
    }

    private bool Take(char expected)
    {
        Space();
        if (Peek != expected)
            return false;
        position++;
        return true;
    }

    private object? Value(int depth)
    {
        if (depth > MaxDepth)
            throw Invalid();
        Space();
        switch (Peek)
        {
            case '{': return Object(depth);
            case '[': return Array(depth);
            case '"': return String();
            case 't': return Literal("true", true);
            case 'f': return Literal("false", false);
            case 'n': return Literal("null", null);
            default: return Number();
        }
    }

    private object? Literal(string word, object? value)
    {
        if (string.CompareOrdinal(text, position, word, 0, word.Length) != 0)
            throw Invalid();
        position += word.Length;
        return value;
    }

    private Dictionary<string, object?> Object(int depth)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        position++;
        if (Take('}'))
            return result;
        do
        {
            Space();
            if (Peek != '"')
                throw Invalid();
            string key = String();
            if (!Take(':'))
                throw Invalid();
            result[key] = Value(depth + 1);
        }
        while (Take(','));
        if (!Take('}'))
            throw Invalid();
        return result;
    }

    private List<object?> Array(int depth)
    {
        var result = new List<object?>();
        position++;
        if (Take(']'))
            return result;
        do
            result.Add(Value(depth + 1));
        while (Take(','));
        if (!Take(']'))
            throw Invalid();
        return result;
    }

    private string String()
    {
        var result = new StringBuilder();
        position++;
        while (true)
        {
            if (position >= text.Length)
                throw Invalid();
            char current = text[position++];
            if (current == '"')
                return result.ToString();
            if (current < ' ')
                throw Invalid();
            result.Append(current == '\\' ? Escape() : current);
        }
    }

    private char Escape()
    {
        if (position >= text.Length)
            throw Invalid();
        char code = text[position++];
        switch (code)
        {
            case '"' or '\\' or '/': return code;
            case 'b': return '\b';
            case 'f': return '\f';
            case 'n': return '\n';
            case 'r': return '\r';
            case 't': return '\t';
            case 'u' when position + 4 <= text.Length && ushort.TryParse(
                text.Substring(position, 4), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out ushort unit):
                position += 4;
                return (char)unit;
            default: throw Invalid();
        }
    }

    private bool Digits()
    {
        int start = position;
        while (Peek is >= '0' and <= '9')
            position++;
        return position > start;
    }

    private object Number()
    {
        int start = position;
        if (Peek == '-')
            position++;
        int integer = position;
        if (!Digits() || (text[integer] == '0' && position - integer > 1))
            throw Invalid();
        if (Peek == '.')
        {
            position++;
            if (!Digits())
                throw Invalid();
        }
        if (Peek is 'e' or 'E')
        {
            position++;
            if (Peek is '+' or '-')
                position++;
            if (!Digits())
                throw Invalid();
        }
        if (!double.TryParse(text.Substring(start, position - start), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double value) || double.IsInfinity(value))
            throw Invalid();
        return value;
    }
}

internal static class JsonExtensions
{
    /// <summary>Valor de la clave, o null si falta.</summary>
    public static object? Get(this Dictionary<string, object?> source, string key) =>
        source.TryGetValue(key, out object? value) ? value : null;
}
