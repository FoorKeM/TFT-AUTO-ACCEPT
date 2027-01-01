using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace TftAutoAccept.Tests;

internal sealed class SingleInstanceTests
{
    [Test]
    public void SecondCopyShowsTheFirstAndClosingAllowsANewOne()
    {
        string name = "TFT-AutoAccept-Test-" + Guid.NewGuid().ToString("N");
        using var shown = new AutoResetEvent(false);
        SingleInstance? Other()
        {
            SingleInstance? result = null;
            var thread = new Thread(() =>
            {
                result = SingleInstance.Acquire(name);
                result?.Dispose();
            });
            thread.Start();
            thread.Join();
            return result;
        }
        SingleInstance first = SingleInstance.Acquire(name)!;
        first.Listen(() => shown.Set());
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.True(Other() == null, "Se abrieron dos copias");
            Assert.True(shown.WaitOne(2000), "No se pidió mostrar la primera");
        }
        first.Dispose();
        Assert.True(Other() != null, "No se pudo abrir después de cerrar");
    }
}

internal sealed class StatusIconsTests
{
    [Test]
    public void EachStateHasItsColor()
    {
        foreach (int side in new[] { 16, 24, 32 })
        {
            using Bitmap active = StatusIcons.Draw(new Size(side, side), active: true);
            using Bitmap inactive = StatusIcons.Draw(new Size(side, side), active: false);
            Color tick = active.GetPixel(side * 27 / 64, side * 42 / 64);
            Color cross = inactive.GetPixel(side / 2, side / 2);
            Assert.True(tick.G > tick.R, "El tick debe ser verde");
            Assert.True(cross.R > cross.G, "La X debe ser roja");
            Assert.Equal((byte)0, active.GetPixel(0, 0).A);
        }
    }
}

internal sealed class LogFileTests : IDisposable
{
    private readonly TemporaryFolder folder = new();

    public void Dispose() => folder.Dispose();

    [Test]
    public void KeepsTheFormatAndRotatesWithTwoCopies()
    {
        Log.Open(folder.FullPath);
        try
        {
            string file = folder.File(App.Name + ".log");
            Log.Info("Conexión lista");
            string line = File.ReadAllText(file);
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(line,
                @"\A\d{4}-\d\d-\d\d \d\d:\d\d:\d\d,\d{3} INFO Conexión lista\n\z"), line);
            string large = new('x', 400_000);
            for (int index = 0; index < 12; index++)
                Log.Warning(large);
            Assert.Equal(3, Directory.GetFiles(folder.FullPath).Length);
            foreach (string path in Directory.GetFiles(folder.FullPath))
                Assert.True(new FileInfo(path).Length <= 1024 * 1024);
        }
        finally
        {
            Log.Close();
        }
    }
}

internal sealed class MessageTests
{
    [Test]
    public void EveryMessageFitsInTheWindow()
    {
        var texts = typeof(Messages).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue())
            .Concat(Enum.GetValues(typeof(Phase)).Cast<Phase>().Select(phase => Messages.ForPhase(phase).Text))
            .Concat(Enum.GetValues(typeof(ErrorKind)).Cast<ErrorKind>().Select(kind => Messages.ForError(kind) + " (HTTP 500)"))
            .ToList();
        Assert.True(texts.Count > 25);
        using var bitmap = new Bitmap(1, 1);
        using Graphics graphics = Graphics.FromImage(bitmap);
        using var font = new Font("Arial", 9);
        foreach (string text in texts)
        {
            SizeF size = graphics.MeasureString(text, font, MainForm.StatusSize.Width);
            Assert.True(size.Height <= MainForm.StatusSize.Height, text);
        }
    }
}
