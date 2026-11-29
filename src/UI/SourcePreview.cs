using static Translator.AppTheme;

namespace Translator;

internal sealed class SourcePreview : TableLayoutPanel
{
    private static readonly string PreferencePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "3MFTranslator", "preview.txt");
    private static bool showPreview = ReadPreference();
    private readonly CheckBox toggle = new()
    {
        AutoSize = true, Text = T("Show source preview", "Mostra anteprima dell’origine"),
        Margin = new Padding(0, 1, 8, 3)
    };
    private readonly PictureBox picture = new()
    {
        Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
        AccessibleName = T("Source project preview", "Anteprima del progetto di origine")
    };
    private readonly Label message = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    private readonly RoundedButton previous = new() { Text = "‹", AccessibleName = T("Previous plate", "Piatto precedente") };
    private readonly RoundedButton next = new() { Text = "›", AccessibleName = T("Next plate", "Piatto successivo") };
    private readonly Label plateLabel = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly RoundedPanel viewport = new(() => Input, 8) { Dock = DockStyle.Fill, Padding = new Padding(5), Margin = Padding.Empty };
    private readonly FlowLayoutPanel navigation = new() { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
    private ProjectThumbnail[] thumbnails = [];
    private int plateIndex;
    private string? source;
    private CancellationTokenSource? pending;
    internal bool PreviewEnabled => toggle.Checked;
    internal int CollapsedHeight => toggle.PreferredSize.Height + toggle.Margin.Vertical + Margin.Vertical;
    internal event EventHandler? PreviewVisibilityChanged;

    internal SourcePreview()
    {
        Dock = DockStyle.Fill;
        ColumnCount = 1;
        RowCount = 2;
        Margin = new Padding(0, 5, 0, 0);
        RowStyles.Add(new RowStyle(SizeType.AutoSize));
        RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var bar = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        toggle.Checked = showPreview;
        toggle.Anchor = AnchorStyles.Left;
        bar.Controls.Add(toggle, 0, 0);
        foreach (RoundedButton button in new[] { previous, next })
        {
            button.AutoSize = false;
            button.Size = new Size(28, 25);
            button.Padding = Padding.Empty;
            button.Margin = new Padding(3, 0, 3, 3);
        }
        navigation.Controls.AddRange([previous, plateLabel, next]);
        bar.Controls.Add(navigation, 1, 0);
        Controls.Add(bar, 0, 0);
        viewport.Controls.Add(picture);
        viewport.Controls.Add(message);
        Controls.Add(viewport, 0, 1);
        previous.Click += (_, _) => ChangePlate(-1);
        next.Click += (_, _) => ChangePlate(1);
        toggle.CheckedChanged += (_, _) =>
        {
            showPreview = toggle.Checked;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PreferencePath)!);
                File.WriteAllText(PreferencePath, showPreview ? "show" : "hide");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            _ = RefreshImage();
            PreviewVisibilityChanged?.Invoke(this, EventArgs.Empty);
        };
        UpdateAppearance();
        UpdateNavigation();
        viewport.Visible = toggle.Checked;
        SetImage(null, T("Open a 3MF to preview it", "Apri un 3MF per vederne l’anteprima"));
    }

    internal void UpdateAppearance()
    {
        toggle.ForeColor = Ink;
        message.ForeColor = Muted;
        plateLabel.ForeColor = Muted;
        viewport.Invalidate();
    }

    internal void SetSource(string path)
    {
        source = path;
        thumbnails = [];
        plateIndex = 0;
        _ = RefreshImage();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (source is not null)
            _ = RefreshImage();
    }

    private void ChangePlate(int offset)
    {
        plateIndex = Math.Clamp(plateIndex + offset, 0, thumbnails.Length - 1);
        _ = RefreshImage();
    }

    private async Task RefreshImage()
    {
        pending?.Cancel();
        pending = null;
        viewport.Visible = toggle.Checked;
        UpdateNavigation();
        SetImage(null, source is null
            ? T("Open a 3MF to preview it", "Apri un 3MF per vederne l’anteprima")
            : T("Loading preview…", "Caricamento anteprima…"));
        if (!toggle.Checked || !IsHandleCreated || source is not string path)
            return;

        using var request = new CancellationTokenSource();
        pending = request;
        ProjectThumbnail[] known = thumbnails;
        int index = plateIndex;
        Bitmap? result = null;
        try
        {
            (known, result) = await Task.Run(() =>
            {
                var found = known.Length == 0 ? ProjectThumbnails.Find(path) : known;
                Bitmap? image = found.Length == 0 ? null : ProjectThumbnails.Read(path, found[index], request.Token);
                return (found, image);
            }, request.Token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException) { }
        finally
        {
            if (pending == request && !IsDisposed)
            {
                pending = null;
                thumbnails = known;
                UpdateNavigation();
                SetImage(result, T("Preview not available", "Anteprima non disponibile"));
            }
            else
                result?.Dispose();
        }
    }

    private void UpdateNavigation()
    {
        navigation.Visible = toggle.Checked && thumbnails.Length > 1;
        previous.Enabled = plateIndex > 0;
        next.Enabled = plateIndex < thumbnails.Length - 1;
        if (thumbnails.Length > 0 && thumbnails[plateIndex].Plate is int plate)
            plateLabel.Text = T($"Plate {plate}", $"Piatto {plate}");
    }

    private void SetImage(Bitmap? image, string text)
    {
        var old = picture.Image;
        picture.Image = image;
        old?.Dispose();
        picture.Visible = image is not null;
        message.Visible = image is null;
        message.Text = text;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            pending?.Cancel();
            pending = null;
            picture.Image?.Dispose();
            picture.Image = null;
        }
        base.Dispose(disposing);
    }

    private static bool ReadPreference()
    {
        try { return File.ReadAllText(PreferencePath).Trim() != "hide"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }
}
