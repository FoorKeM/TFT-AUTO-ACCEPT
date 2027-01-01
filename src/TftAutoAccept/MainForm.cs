using System;
using System.Drawing;
using System.Windows.Forms;

namespace TftAutoAccept;

/// <summary>
/// Ventana compacta e icono de bandeja, ambos en el hilo principal. No hay
/// sondeo: el motor avisa y la ventana se actualiza solo si hay un cambio.
/// </summary>
internal sealed class MainForm : Form
{
    private const int MaxTooltip = 63; // Límite de NotifyIcon.

    internal static readonly Size StatusSize = new(244, 50);

    private readonly AcceptEngine engine;
    private readonly Label status;
    private StatusIcons? icons;
    private bool closing;

    public MainForm(AcceptEngine engine)
    {
        this.engine = engine;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = App.Name;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor = Palette.Background;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.WindowsDefaultLocation;
        ClientSize = new Size(260, 160);
        Font = new Font("Arial", 9);

        Label title = Ui.Label(App.Name, Color.White, new Rectangle(5, 7, 250, 22));
        title.Font = new Font("Arial", 12, FontStyle.Bold);
        status = Ui.Label("", Color.Gray, new Rectangle(new Point(8, 30), StatusSize));
        Label delay = Ui.Label("Espera: 1 segundo", Palette.Hint, new Rectangle(5, 82, 250, 18));
        ToggleButton = Ui.Button("", Palette.Green, new Rectangle(55, 110, 150, 34));
        ToggleButton.Click += (_, _) => SetActive(!engine.IsActive);
        Controls.AddRange(new Control[] { title, status, delay, ToggleButton });
        ResumeLayout(performLayout: false);

        ShowActivation();
        Display(Messages.Disabled, Tone.Muted);
        _ = Handle; // Permite recibir avisos del motor desde el principio.
        engine.StatusChanged += message => Post(() => Apply(message));
    }

    public Button ToggleButton { get; }

    public string StatusText => status.Text;

    /// <summary>Icono de bandeja; se crea la primera vez que se oculta.</summary>
    public NotifyIcon? Tray { get; private set; }

    public MenuItem? TrayToggle { get; private set; }

    public MenuItem? TrayShow { get; private set; }

    public MenuItem? TrayExit { get; private set; }

    /// <summary>Pregunta de cierre abierta, o null.</summary>
    public CloseDialog? Question { get; private set; }

    /// <summary>Ejecuta la acción en el hilo de la ventana. Se puede llamar desde cualquier hilo.</summary>
    public void Post(Action action)
    {
        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // La ventana ya se cerró.
        }
    }

    public void SetActive(bool active)
    {
        if (closing || active == engine.IsActive)
            return;
        if (active)
            engine.Activate();
        else
            engine.Deactivate();
        ShowActivation();
        Display(active ? Messages.Enabled : Messages.Disabled, active ? Tone.Normal : Tone.Muted);
    }

    public void Display(string text, Tone tone)
    {
        status.Text = text;
        status.ForeColor = Palette.For(tone);
        UpdateTooltip();
    }

    private void Apply(StatusMessage message)
    {
        if (closing || !engine.IsCurrent(message))
            return;
        if (message.Fatal)
        {
            engine.Deactivate();
            ShowActivation();
        }
        Display(message.Text, message.Tone);
    }

    private void ShowActivation()
    {
        bool active = engine.IsActive;
        ToggleButton.Text = active ? "Desactivar" : "Activar Auto-Aceptar";
        ToggleButton.BackColor = active ? Palette.Red : Palette.Green;
        ToggleButton.FlatAppearance.MouseOverBackColor = ToggleButton.FlatAppearance.MouseDownBackColor =
            active ? Palette.RedPressed : Palette.GreenPressed;
        if (Tray == null)
            return;
        Tray.Icon = icons!.For(active);
        TrayToggle!.Text = active ? "Desactivar" : "Activar";
    }

    private void UpdateTooltip()
    {
        if (Tray == null)
            return;
        string text = App.Name + "\n" + status.Text.Split('\n')[0];
        Tray.Text = text.Length <= MaxTooltip ? text : text.Substring(0, MaxTooltip - 1) + "…";
    }

    /// <summary>Oculta la ventana. Conserva el estado activado o desactivado.</summary>
    public void HideToTray()
    {
        if (closing)
            return;
        if (!Native.HasTaskbar())
        {
            // Sin barra de tareas no habría forma de volver a la ventana.
            Log.Warning("Bandeja no disponible");
            Display("No se pudo abrir la bandeja. La ventana seguirá visible.", Tone.Error);
            return;
        }
        if (Tray == null)
            CreateTray();
        Hide();
    }

    private void CreateTray()
    {
        icons = new StatusIcons(SystemInformation.SmallIconSize);
        TrayToggle = new MenuItem("", (_, _) => SetActive(!engine.IsActive));
        TrayShow = new MenuItem("Mostrar", (_, _) => ShowWindow()) { DefaultItem = true };
        TrayExit = new MenuItem("Salir", (_, _) => Exit());
        Tray = new NotifyIcon
        {
            ContextMenu = new ContextMenu(new[] { TrayToggle, TrayShow, new MenuItem("-"), TrayExit }),
        };
        Tray.MouseClick += (_, click) =>
        {
            if (click.Button == MouseButtons.Left)
                ShowWindow();
        };
        ShowActivation();
        UpdateTooltip();
        Tray.Visible = true;
    }

    public void ShowWindow()
    {
        if (closing)
            return;
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        Question?.Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (!closing && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            AskClose();
        }
        else
        {
            StopEverything(); // Incluye el cierre de sesión de Windows.
        }
    }

    private void AskClose()
    {
        CloseChoice choice;
        using (Question = new CloseDialog())
        {
            Question.ShowDialog(this);
            choice = Question.Selected;
        }
        Question = null;
        if (choice == CloseChoice.Hide)
            HideToTray();
        else if (choice == CloseChoice.Exit)
            Exit();
    }

    public void Exit()
    {
        if (closing)
            return;
        StopEverything();
        if (Question != null)
            Question.DialogResult = DialogResult.Cancel;
        Hide();
        Application.ExitThread();
    }

    private void StopEverything()
    {
        if (closing)
            return;
        closing = true;
        engine.Stop();
        if (Tray != null)
            Tray.Visible = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Tray?.Dispose();
            icons?.Dispose();
        }
        base.Dispose(disposing);
    }
}
