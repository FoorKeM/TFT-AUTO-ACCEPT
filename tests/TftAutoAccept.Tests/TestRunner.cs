using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace TftAutoAccept.Tests;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class TestAttribute : Attribute
{
}

internal sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message)
    {
    }
}

internal static class Assert
{
    public static void True(bool condition, string message = "Se esperaba true")
    {
        if (!condition)
            throw new AssertionException(message);
    }

    public static void False(bool condition, string message = "Se esperaba false") => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string context = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException($"{context} Esperado <{expected}>, obtenido <{actual}>");
    }

    public static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, string context = "") =>
        Equal(string.Join(" | ", expected), string.Join(" | ", actual), context);

    public static ClientException Fails(ErrorKind kind, Action action, string context = "")
    {
        try
        {
            action();
        }
        catch (ClientException error)
        {
            Equal(kind, error.Kind, context);
            return error;
        }
        throw new AssertionException($"{context} Se esperaba el error {kind}");
    }

    /// <summary>Espera una condición que cumple otro hilo.</summary>
    public static void Eventually(Func<bool> condition, string message, double seconds = 5)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            True(watch.Elapsed.TotalSeconds < seconds, message);
            Thread.Sleep(5);
        }
    }
}

/// <summary>
/// Ejecutor mínimo sin paquetes externos. Cada prueba usa una instancia nueva
/// de su clase; si es IDisposable, se libera al terminar.
/// </summary>
internal static class TestRunner
{
    private static int Main(string[] arguments)
    {
        if (arguments.Length == 1 && arguments[0] == Helper.Option)
            return Helper.WaitForEnd();
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        if (arguments.Length == 2 && arguments[0] == "--smoke")
            return SmokeExe.Run(arguments[1]);
        // "--part 2/4" ejecuta una parte; build.ps1 lanza todas a la vez.
        int part = 1, parts = 1;
        if (arguments.Length == 2 && arguments[0] == "--part")
        {
            string[] values = arguments[1].Split('/');
            part = int.Parse(values[0]);
            parts = int.Parse(values[1]);
        }
        string filter = arguments.Length == 1 ? arguments[0] : "";
        var tests = typeof(TestRunner).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttribute<TestAttribute>() != null)
            .Select(method => (Method: method, Name: method.DeclaringType!.Name + "." + method.Name))
            .Where(test => test.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderBy(test => test.Name, StringComparer.Ordinal)
            .Where((_, index) => index % parts == part - 1)
            .ToList();
        int failed = 0;
        var watch = Stopwatch.StartNew();
        foreach ((MethodInfo method, string name) in tests)
        {
            Exception? error = Execute(method);
            if (error == null)
                continue;
            failed++;
            Console.WriteLine($"FALLO {name}\n{error}\n");
        }
        Console.WriteLine($"{tests.Count} pruebas en {watch.Elapsed.TotalSeconds:0.0} s; {failed} fallos");
        return failed == 0 && tests.Count > 0 ? 0 : 1;
    }

    private static Exception? Execute(MethodInfo method)
    {
        Logs.Clear();
        object? instance = null;
        Exception? failure = null;
        try
        {
            instance = Activator.CreateInstance(method.DeclaringType!);
            method.Invoke(instance, null);
        }
        catch (TargetInvocationException error)
        {
            failure = error.InnerException;
        }
        try
        {
            (instance as IDisposable)?.Dispose();
        }
        catch (Exception error)
        {
            failure ??= error;
        }
        return failure;
    }
}

/// <summary>Mensajes del registro propio durante una prueba; no se escribe en disco.</summary>
internal static class Logs
{
    private static readonly List<string> Lines = new();

    static Logs() => Log.Sink = (level, message) =>
    {
        lock (Lines)
            Lines.Add(level + " " + message);
    };

    public static void Clear()
    {
        lock (Lines)
            Lines.Clear();
    }

    public static List<string> All
    {
        get
        {
            lock (Lines)
                return Lines.ToList();
        }
    }

    public static int Count(string text) => All.Count(line => line.Contains(text));
}
