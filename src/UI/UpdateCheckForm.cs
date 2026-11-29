using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using static Translator.AppTheme;

namespace Translator;

internal sealed class UpdateCheckForm : Form
{
    private readonly Label status = new()
    {
        AutoSize = true, MinimumSize = new Size(350, 0), MaximumSize = new Size(460, 0),
        Margin = new Padding(0, 0, 0, 15)
    };
    private readonly RoundedButton install = new(primary: true)
    {
        Text = T("Download and install", "Scarica e installa"), Visible = false
    };
    private readonly RoundedButton close = new() { Text = T("Close", "Chiudi"), DialogResult = DialogResult.Cancel };
    private AppRelease? release;

    internal UpdateCheckForm(AppRelease? knownRelease = null)
    {
        Text = T("Application updates", "Aggiornamenti dell’app");
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 10F);
        BackColor = Canvas;
        ForeColor = Ink;
        ShowInTaskbar = false;
        MaximizeBox = false;
        MinimizeBox = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, Padding = new Padding(18) };
        layout.Controls.Add(new Label
        {
            Text = T($"Installed version {AppUpdates.InstalledVersion}", $"Versione installata {AppUpdates.InstalledVersion}"),
            AutoSize = true, Font = new Font("Segoe UI Semibold", 15F), Margin = new Padding(0, 0, 0, 10)
        });
        status.Text = T("Checking GitHub for updates…", "Ricerca aggiornamenti su GitHub…");
        layout.Controls.Add(status);
        var open = new RoundedButton { Text = T("Open release page", "Apri pagina della release") };
        open.Click += (_, _) =>
        {
            try
            {
                using Process? browser = Process.Start(new ProcessStartInfo(AppUpdates.ReleasesPage.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                status.Text = T("Could not open the release page in the browser.", "Impossibile aprire la pagina della release nel browser.");
            }
        };
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, WrapContents = false
        };
        actions.Controls.AddRange([close, open, install]);
        layout.Controls.Add(actions);
        Controls.Add(layout);
        CancelButton = close;
        ActiveControl = close;
        install.Click += async (_, _) => await InstallUpdate();
        if (knownRelease is not null)
            ShowRelease(knownRelease);
        else
            Shown += async (_, _) => await CheckForUpdates();
    }

    internal static bool IsUpdateError(Exception error) =>
        error is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or OperationCanceledException or InvalidOperationException or Win32Exception;

    private async Task CheckForUpdates()
    {
        using var lifetime = new CancellationTokenSource();
        FormClosedEventHandler cancel = (_, _) => lifetime.Cancel();
        FormClosed += cancel;
        try
        {
            AppRelease latest = await AppUpdates.CheckLatestRelease(lifetime.Token);
            if (!lifetime.IsCancellationRequested)
                ShowRelease(latest);
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (!lifetime.IsCancellationRequested)
                status.Text = T("Could not check for updates. You can still open the release page.",
                    "Impossibile verificare gli aggiornamenti. Puoi comunque aprire la pagina della release.");
        }
        finally
        {
            FormClosed -= cancel;
        }
    }

    private void ShowRelease(AppRelease latest)
    {
        if (latest.Version <= AppUpdates.InstalledVersion)
        {
            status.Text = T("You have the latest release.", "Hai già la versione più recente.");
            return;
        }
        release = latest;
        close.Text = T("Later", "Più tardi");
        bool canInstall = AppUpdates.CanInstall && latest.Package is not null;
        install.Visible = canInstall;
        status.Text = canInstall
            ? T($"Version {latest.Version} is available. Download it and restart to install?",
                $"La versione {latest.Version} è disponibile. Vuoi scaricarla e riavviare per installarla?")
            : T($"Version {latest.Version} is available on the release page.",
                $"La versione {latest.Version} è disponibile dalla pagina della release.");
    }

    private async Task InstallUpdate()
    {
        if (release is null)
            return;
        using var lifetime = new CancellationTokenSource();
        FormClosedEventHandler cancel = (_, _) => lifetime.Cancel();
        FormClosed += cancel;
        string? directory = null;
        bool handedOff = false;
        install.Enabled = false;
        close.Text = T("Cancel", "Annulla");
        status.Text = T("Downloading update…", "Scaricamento aggiornamento…");
        try
        {
            directory = UpdateInstaller.CreateStagingDirectory();
            var progress = new Progress<int>(percentage =>
            {
                if (!lifetime.IsCancellationRequested && !IsDisposed)
                    status.Text = T($"Downloading update… {percentage}%", $"Scaricamento aggiornamento… {percentage}%");
            });
            await AppUpdates.DownloadExecutable(release, directory, progress, lifetime.Token);
            lifetime.Token.ThrowIfCancellationRequested();
            UpdateInstaller.StartWorker(directory, release.Version);
            handedOff = true;
            DialogResult = DialogResult.OK;
        }
        catch (Exception error) when (IsUpdateError(error))
        {
            if (!lifetime.IsCancellationRequested)
            {
                status.Text = T("The update could not be prepared. Try again or open the release page.",
                    "Impossibile preparare l’aggiornamento. Riprova o apri la pagina della release.") +
                    Environment.NewLine + error.Message;
                close.Text = T("Later", "Più tardi");
                install.Enabled = true;
            }
        }
        finally
        {
            FormClosed -= cancel;
            if (!handedOff && directory is not null)
                UpdateInstaller.CleanStagingDirectory(directory);
        }
    }
}
