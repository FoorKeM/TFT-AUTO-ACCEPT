using System.Drawing;
using System.Windows.Forms;

namespace TftAutoAccept;

internal enum CloseChoice
{
    Cancel,
    Hide,
    Exit,
}

/// <summary>Pregunta de la X: ocultar, salir o cancelar.</summary>
internal sealed class CloseDialog : Form
{
    public CloseDialog()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Cerrar " + App.Name;
        BackColor = Palette.Background;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(380, 192);
        Font = new Font("Arial", 9);

        var question = Ui.Label("¿Qué quieres hacer?", Color.White, new Rectangle(10, 16, 360, 24));
        question.Font = new Font("Arial", 12, FontStyle.Bold);
        var details = Ui.Label("Ocultar mantiene el programa funcionando en segundo plano.\nSalir lo detiene por completo.",
            Palette.Detail, new Rectangle(10, 46, 360, 38));
        HideButton = Choice("Ocultar en bandeja", CloseChoice.Hide, Palette.Green, new Rectangle(68, 98, 144, 34));
        ExitButton = Choice("Salir", CloseChoice.Exit, Palette.Red, new Rectangle(222, 98, 90, 34));
        DismissButton = Choice("Cancelar", CloseChoice.Cancel, Palette.Background, new Rectangle(145, 148, 90, 28));
        DismissButton.ForeColor = Palette.Detail;
        Controls.AddRange(new Control[] { question, details, HideButton, ExitButton, DismissButton });
        AcceptButton = HideButton;
        CancelButton = DismissButton;
        ResumeLayout(performLayout: false);
    }

    public CloseChoice Selected { get; private set; } = CloseChoice.Cancel;

    public Button HideButton { get; }

    public Button ExitButton { get; }

    public Button DismissButton { get; }

    private Button Choice(string text, CloseChoice choice, Color color, Rectangle bounds)
    {
        Button button = Ui.Button(text, color, bounds);
        button.Click += (_, _) =>
        {
            Selected = choice;
            DialogResult = DialogResult.OK;
        };
        return button;
    }
}

internal static class Ui
{
    // El dibujo de texto de GDI junta "T A" hasta borrar el espacio; GDI+ no.
    public static Label Label(string text, Color color, Rectangle bounds) => new()
    {
        Text = text,
        ForeColor = color,
        Bounds = bounds,
        TextAlign = ContentAlignment.MiddleCenter,
        UseMnemonic = false,
        UseCompatibleTextRendering = true,
    };

    public static Button Button(string text, Color color, Rectangle bounds)
    {
        var button = new Button
        {
            Text = text,
            ForeColor = Color.White,
            BackColor = color,
            Bounds = bounds,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            UseMnemonic = false,
            UseCompatibleTextRendering = true,
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }
}
