using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using OasisPatcher;

internal static class OasisPatcherProgram
{
    [STAThread]
    private static void Main(string[] args)
    {
        string error;
        if (!ValidateStartupArguments(args, out error))
        {
            MessageBox.Show(error, "Oasis artwork patcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        bool firstInstance;
        using (Mutex mutex = new Mutex(true, "Local\\YggdraOasisArtworkPatcher", out firstInstance))
        {
            if (!firstInstance)
            {
                MessageBox.Show("The Oasis artwork patcher is already open. Close the older patcher window, then open this version.", "Oasis artwork patcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new OasisPatcherForm());
        }
    }
    internal static bool ValidateStartupArguments(string[] args, out string error)
    {
        error = null;
        if (args == null || args.Length == 0) return true;
        error = "Open the program, then drop each WebP into its matching artwork slot. Command-line files and ZIP archives are not opened.";
        return false;
    }
}

internal sealed class OasisPatcherForm : Form
{
    internal static readonly Color BackgroundColor = Color.FromArgb(16, 24, 32);
    internal static readonly Color PanelColor = Color.FromArgb(25, 39, 50);
    internal static readonly Color TextColor = Color.FromArgb(235, 243, 246);
    internal static readonly Color MutedColor = Color.FromArgb(168, 187, 200);
    internal static readonly Color AccentColor = Color.FromArgb(125, 223, 193);
    internal static readonly Color WarningColor = Color.FromArgb(244, 206, 132);
    internal static readonly Color ErrorColor = Color.FromArgb(255, 151, 148);
    private static readonly string[] RequiredNames = {
        "bustup73.webp", "bustup72.webp", "EX_EvtCg.webp", "EvtCg.webp", "bustup75.webp"
    };
    private static readonly string[] FriendlyNames = {
        "Yggdra portrait 73", "Yggdra portrait 72", "Gallery thumbnail", "Oasis scene CG", "Oasis fairy"
    };
    private TextBox gamePath;
    private Button browseGame, applyButton, validateButton, restoreButton;
    private Label statusLabel, gameStatusLabel, readyLabel;
    private RichTextBox log;
    private ProgressBar progressBar;
    private readonly Dictionary<string, ArtworkSlot> slots = new Dictionary<string, ArtworkSlot>(StringComparer.OrdinalIgnoreCase);
    private readonly ToolTip toolTips = new ToolTip { AutoPopDelay = 20000, InitialDelay = 350, ReshowDelay = 100 };
    private bool busy, canRestore;
    private string inspectedGamePath;
    private int activeInspections;

    public OasisPatcherForm()
    {
        Text = "Oasis artwork patcher 2.1";
        BackColor = BackgroundColor;
        ForeColor = TextColor;
        Font = new Font("Segoe UI", 9.5f);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(940, 930);
        MinimumSize = new Size(850, 870);
        AutoScaleMode = AutoScaleMode.Dpi;
        BuildLayout();
        UpdateButtons();
        SetStatus("Add a WebP to each slot. Filenames can be anything.", MutedColor);
        AppendLog("Ready. No artwork or game files have been inspected. Each slot reads only the image you explicitly select.");
        FormClosing += delegate(object sender, FormClosingEventArgs e) {
            if (!busy) return;
            e.Cancel = true;
            SetStatus("Please wait for the active game operation to finish before closing.", WarningColor);
        };
        FormClosed += delegate { toolTips.Dispose(); };
    }

    private void BuildLayout()
    {
        TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(25, 18, 25, 17), ColumnCount = 1, RowCount = 9 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        int[] fixedHeights = { 82, 89, 29, 357, 47, 47, 8 };
        foreach (int height in fixedHeights) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        Controls.Add(layout);

        Panel header = new Panel { Dock = DockStyle.Fill };
        Label title = NewLabel("Oasis artwork patcher", TextColor, 23, FontStyle.Bold);
        title.SetBounds(-2, 0, 790, 42);
        Label description = NewLabel("Drop one WebP into each slot. Files are imported as-is; dimensions may differ.", MutedColor, 10, FontStyle.Regular);
        description.SetBounds(1, 47, 790, 26);
        header.Controls.Add(title); header.Controls.Add(description); layout.Controls.Add(header, 0, 0);

        TableLayoutPanel gamePanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = new Padding(0, 0, 0, 9) };
        gamePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); gamePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 102));
        gamePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 23)); gamePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 33)); gamePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
        Label gameTitle = NewLabel("1  Choose the installed game folder", TextColor, 10, FontStyle.Bold);
        gameTitle.Dock = DockStyle.Fill; gamePanel.Controls.Add(gameTitle, 0, 0); gamePanel.SetColumnSpan(gameTitle, 2);
        // This default is display text only; it does not inspect any game files.
        // Start empty so each user explicitly selects their game installation folder.
        gamePath = new TextBox { Dock = DockStyle.Fill, Text = String.Empty, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(237, 244, 247), ForeColor = BackgroundColor, Margin = new Padding(0, 3, 10, 3) };
        gameStatusLabel = NewLabel("Not inspected. Game files are read only when you click Validate game or Apply patch.", MutedColor, 8.5f, FontStyle.Regular);
        gameStatusLabel.Dock = DockStyle.Fill;
        gamePath.TextChanged += delegate {
            inspectedGamePath = null; canRestore = false;
            gameStatusLabel.Text = "Not inspected. Game files are read only when you click Validate game or Apply patch.";
            gameStatusLabel.ForeColor = MutedColor; UpdateButtons();
        };
        browseGame = NewButton("Browse…", false); browseGame.Dock = DockStyle.Fill; browseGame.Margin = new Padding(0);
        browseGame.Click += BrowseGame;
        gamePanel.Controls.Add(gamePath, 0, 1); gamePanel.Controls.Add(browseGame, 1, 1);
        gamePanel.Controls.Add(gameStatusLabel, 0, 2); gamePanel.SetColumnSpan(gameStatusLabel, 2); layout.Controls.Add(gamePanel, 0, 1);

        TableLayoutPanel artworkHeading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0) };
        artworkHeading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65)); artworkHeading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        Label choose = NewLabel("2  Add your artwork — any filename, WebP format", TextColor, 10, FontStyle.Bold); choose.Dock = DockStyle.Fill;
        readyLabel = NewLabel("0 of 5 ready", MutedColor, 9, FontStyle.Bold); readyLabel.Dock = DockStyle.Fill; readyLabel.TextAlign = ContentAlignment.TopRight;
        artworkHeading.Controls.Add(choose, 0, 0); artworkHeading.Controls.Add(readyLabel, 1, 0); layout.Controls.Add(artworkHeading, 0, 2);

        TableLayoutPanel cardGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = new Padding(0, 0, 0, 8) };
        cardGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); cardGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (int i = 0; i < 3; i++) cardGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 33.333f));
        for (int i = 0; i < RequiredNames.Length; i++)
        {
            string key = RequiredNames[i];
            ArtworkSlot slot = new ArtworkSlot(key, FriendlyNames[i], i == 4);
            slot.Dock = DockStyle.Fill;
            slot.Margin = new Padding(i % 2 == 0 ? 0 : 5, 0, i % 2 == 0 && i != 4 ? 5 : 0, 8);
            slot.BrowseRequested += delegate { BrowseArtwork(key); };
            slot.ClearRequested += delegate { ClearArtwork(key); };
            slot.FileDropped += delegate(string path) { SelectArtwork(key, path); };
            slots.Add(key, slot); cardGrid.Controls.Add(slot, i % 2, i / 2);
            if (i == 4) cardGrid.SetColumnSpan(slot, 2);
        }
        layout.Controls.Add(cardGrid, 0, 3);

        FlowLayoutPanel actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0) };
        applyButton = NewButton("3  Apply patch", true); applyButton.Size = new Size(166, 36); applyButton.Margin = new Padding(0, 0, 10, 0); applyButton.Click += ApplyPatch;
        validateButton = NewButton("Validate game", false); validateButton.Size = new Size(143, 36); validateButton.Margin = new Padding(0, 0, 10, 0); validateButton.Click += ValidateGame;
        restoreButton = NewButton("Restore originals", false); restoreButton.Size = new Size(143, 36); restoreButton.Margin = new Padding(0); restoreButton.Click += RestoreBackup;
        actions.Controls.Add(applyButton); actions.Controls.Add(validateButton); actions.Controls.Add(restoreButton); layout.Controls.Add(actions, 0, 4);

        statusLabel = NewLabel(String.Empty, MutedColor, 9, FontStyle.Regular); statusLabel.Dock = DockStyle.Fill; statusLabel.Padding = new Padding(1, 2, 1, 3); layout.Controls.Add(statusLabel, 0, 5);
        progressBar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Blocks, Margin = new Padding(0, 0, 0, 3) }; layout.Controls.Add(progressBar, 0, 6);
        log = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false, WordWrap = true, BackColor = Color.FromArgb(11, 19, 27), ForeColor = Color.FromArgb(195, 212, 224), BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9), Margin = new Padding(0, 8, 0, 0) };
        layout.Controls.Add(log, 0, 7);
        Label footer = NewLabel("Backups are created before patching. The fairy slot changes only the oasis references. The game is never launched.", MutedColor, 8.5f, FontStyle.Regular);
        footer.Dock = DockStyle.Fill; footer.TextAlign = ContentAlignment.BottomLeft; layout.Controls.Add(footer, 0, 8);
    }

    internal static Label NewLabel(string text, Color color, float size, FontStyle style)
    {
        return new Label { Text = text, ForeColor = color, Font = new Font("Segoe UI", size, style), BackColor = Color.Transparent, Margin = new Padding(0), AutoSize = false };
    }
    internal static Button NewButton(string text, bool primary)
    {
        Button button = new Button { Text = text, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false, BackColor = primary ? AccentColor : Color.FromArgb(46, 66, 80), ForeColor = primary ? Color.FromArgb(15, 43, 35) : TextColor, Font = new Font("Segoe UI", 9.5f, primary ? FontStyle.Bold : FontStyle.Regular), Cursor = Cursors.Hand };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(166, 240, 216) : Color.FromArgb(64, 87, 102);
        return button;
    }

    private void BrowseGame(object sender, EventArgs e)
    {
        if (busy) return;
        using (FolderBrowserDialog dialog = new FolderBrowserDialog())
        {
            dialog.Description = "Choose the Yggdra Union folder containing the game executable and assets folder.";
            dialog.SelectedPath = gamePath.Text.Trim(); dialog.ShowNewFolderButton = false;
            if (dialog.ShowDialog(this) == DialogResult.OK) gamePath.Text = dialog.SelectedPath;
        }
    }
    private void BrowseArtwork(string key)
    {
        if (busy) return;
        using (OpenFileDialog dialog = new OpenFileDialog())
        {
            dialog.Title = "Choose WebP artwork for " + slots[key].FriendlyName;
            dialog.Filter = "WebP images (*.webp)|*.webp|All files (*.*)|*.*";
            dialog.Multiselect = false;
            if (dialog.ShowDialog(this) == DialogResult.OK) SelectArtwork(key, dialog.FileName);
        }
    }
    private void ClearArtwork(string key)
    {
        if (busy) return;
        ArtworkSlot slot = slots[key]; slot.Version++;
        slot.SourcePath = null; slot.SelectionValid = false; slot.Checking = false;
        slot.DisplayEmpty(); toolTips.SetToolTip(slot.StatusLabel, String.Empty); toolTips.SetToolTip(slot.FileLabel, String.Empty);
        UpdateButtons(); UpdateArtworkSummary();
    }
    private void SelectArtwork(string key, string path)
    {
        if (busy) return;
        ArtworkSlot slot = slots[key]; int version = ++slot.Version;
        slot.SourcePath = path; slot.SelectionValid = false; slot.Checking = true;
        slot.DisplayChecking(path); toolTips.SetToolTip(slot.FileLabel, path);
        activeInspections++; UpdateButtons(); UpdateArtworkSummary();
        BackgroundWorker inspector = new BackgroundWorker();
        inspector.DoWork += delegate(object sender, DoWorkEventArgs e) { e.Result = OasisPatchEngine.InspectArtwork(key, path); };
        inspector.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs e) {
            if (IsDisposed || Disposing) { inspector.Dispose(); return; }
            try {
            BeginInvoke(new Action(delegate {
            if (IsDisposed || Disposing) { inspector.Dispose(); return; }
            if (slot.Version == version)
            {
                slot.Checking = false;
                if (e.Error != null)
                {
                    slot.SelectionValid = false; slot.DisplayError(e.Error.Message, 0, 0);
                    toolTips.SetToolTip(slot.StatusLabel, e.Error.Message);
                    AppendLog(slot.FriendlyName + ": " + e.Error.Message);
                }
                else
                {
                    ArtworkSelection selection = (ArtworkSelection)e.Result;
                    slot.SelectionValid = selection != null && selection.IsValid;
                    if (selection == null)
                    {
                        slot.DisplayError("The image could not be checked. Choose a WebP file.", 0, 0);
                    }
                    else
                    {
                        string message = selection.Message ?? (selection.IsValid ? "Ready" : "This image is not usable.");
                        string notes = selection.Notes == null ? String.Empty : String.Join(" ", selection.Notes.ToArray());
                        if (selection.IsValid)
                        {
                            if (!String.IsNullOrWhiteSpace(selection.FilePath)) slot.SourcePath = selection.FilePath;
                            slot.DisplayReady(selection.Width, selection.Height, notes);
                        }
                        else slot.DisplayError(message, selection.Width, selection.Height);
                        toolTips.SetToolTip(slot.StatusLabel, message + (String.IsNullOrEmpty(notes) ? String.Empty : Environment.NewLine + notes));
                        AppendLog(slot.FriendlyName + ": " + message + (String.IsNullOrEmpty(notes) ? String.Empty : " " + notes));
                    }
                }
            }
            activeInspections--;
            UpdateButtons(); UpdateArtworkSummary(); inspector.Dispose();
            }));
            } catch (InvalidOperationException) { inspector.Dispose(); }
        };
        inspector.RunWorkerAsync();
    }
    private void UpdateArtworkSummary()
    {
        if (busy) return;
        int ready = ReadyCount(); int errors = 0; int checking = 0;
        foreach (ArtworkSlot slot in slots.Values)
        {
            if (slot.Checking) checking++;
            else if (!String.IsNullOrEmpty(slot.SourcePath) && !slot.SelectionValid) errors++;
        }
        if (checking > 0) SetStatus("Checking selected artwork. Other slots can still be changed.", MutedColor);
        else if (errors > 0) SetStatus(ready + " of 5 ready. Fix the highlighted slot" + (errors == 1 ? String.Empty : "s") + "; your other selections are kept.", WarningColor);
        else if (ready == 5) SetStatus("All five slots are ready. Apply patch will check the game and create a backup first.", AccentColor);
        else SetStatus(ready + " of 5 ready. Add a WebP to each remaining slot; filenames can be anything.", MutedColor);
    }
    private int ReadyCount()
    {
        int result = 0; foreach (ArtworkSlot slot in slots.Values) if (slot.SelectionValid && !slot.Checking) result++; return result;
    }

    private void ValidateGame(object sender, EventArgs e)
    {
        string game = gamePath.Text.Trim();
        RunGameOperation("Checking the selected game folder…", delegate(Action<string> report) {
            return new OperationResult { Game = OasisPatchEngine.InspectGame(game) };
        }, delegate(OperationResult result) {
            inspectedGamePath = game; canRestore = result.Game.CanRestore;
            gameStatusLabel.Text = result.Game.Message; gameStatusLabel.ForeColor = result.Game.IsValid ? AccentColor : WarningColor;
            AppendLog(result.Game.Message);
            SetStatus(result.Game.IsValid ? "Game validation passed. Add any remaining artwork, then apply." : result.Game.Message, result.Game.IsValid ? AccentColor : WarningColor);
        });
    }
    private void ApplyPatch(object sender, EventArgs e)
    {
        if (ReadyCount() != 5 || activeInspections != 0) return;
        string game = gamePath.Text.Trim();
        Dictionary<string, string> selected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in RequiredNames) selected.Add(key, slots[key].SourcePath);
        RunGameOperation("Checking the game and artwork, creating a backup, and applying the patch…", delegate(Action<string> report) {
            return new OperationResult { Report = OasisPatchEngine.ApplyFiles(game, selected, report) };
        }, delegate(OperationResult result) {
            if (!result.Report.Success) throw new InvalidOperationException(result.Report.Message);
            inspectedGamePath = game; canRestore = true;
            gameStatusLabel.Text = "Patch applied. A backup is available to restore."; gameStatusLabel.ForeColor = AccentColor;
            AppendLog(result.Report.Message);
            if (!String.IsNullOrWhiteSpace(result.Report.BackupPath)) AppendLog("Backup: " + result.Report.BackupPath);
            SetStatus("Patch applied. All five selections are installed, with the fairy isolated to the oasis references.", AccentColor);
        });
    }
    private void RestoreBackup(object sender, EventArgs e)
    {
        string game = gamePath.Text.Trim();
        RunGameOperation("Restoring original game files…", delegate(Action<string> report) {
            return new OperationResult { Report = OasisPatchEngine.Restore(game, report) };
        }, delegate(OperationResult result) {
            if (!result.Report.Success) throw new InvalidOperationException(result.Report.Message);
            canRestore = false; inspectedGamePath = null;
            gameStatusLabel.Text = "Backup restored. Validate the game before applying another patch."; gameStatusLabel.ForeColor = AccentColor;
            AppendLog(result.Report.Message); SetStatus("Backup restored. Your artwork selections remain available.", AccentColor);
        });
    }
    private void RunGameOperation(string title, Func<Action<string>, OperationResult> action, Action<OperationResult> completed)
    {
        if (busy || activeInspections != 0) return;
        busy = true; UpdateButtons(); SetStatus(title, MutedColor); AppendLog("\n" + title);
        progressBar.Style = ProgressBarStyle.Marquee; progressBar.MarqueeAnimationSpeed = 25;
        BackgroundWorker worker = new BackgroundWorker { WorkerReportsProgress = true };
        worker.DoWork += delegate(object sender, DoWorkEventArgs e) { e.Result = action(delegate(string message) { worker.ReportProgress(0, message); }); };
        worker.ProgressChanged += delegate(object sender, ProgressChangedEventArgs e) { if (e.UserState != null) AppendLog(e.UserState.ToString()); };
        worker.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs e) {
            progressBar.MarqueeAnimationSpeed = 0; progressBar.Style = ProgressBarStyle.Blocks; progressBar.Value = 0; busy = false;
            try { if (e.Error != null) throw e.Error; completed((OperationResult)e.Result); }
            catch (Exception error) { AppendLog("ERROR: " + error.Message); SetStatus("The operation did not complete. " + error.Message, ErrorColor); }
            finally { UpdateButtons(); worker.Dispose(); }
        };
        worker.RunWorkerAsync();
    }
    private void UpdateButtons()
    {
        if (applyButton == null) return;
        bool hasGame = !String.IsNullOrWhiteSpace(gamePath.Text); int ready = ReadyCount();
        gamePath.Enabled = !busy; browseGame.Enabled = !busy;
        foreach (ArtworkSlot slot in slots.Values) slot.SetInteractive(!busy);
        applyButton.Enabled = !busy && activeInspections == 0 && ready == 5 && hasGame;
        applyButton.BackColor = applyButton.Enabled ? AccentColor : Color.FromArgb(48, 77, 69);
        applyButton.ForeColor = applyButton.Enabled ? Color.FromArgb(15, 43, 35) : Color.FromArgb(149, 176, 166);
        validateButton.Enabled = !busy && activeInspections == 0 && hasGame;
        restoreButton.Enabled = !busy && activeInspections == 0 && canRestore && String.Equals(inspectedGamePath, gamePath.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        readyLabel.Text = ready + " of 5 ready"; readyLabel.ForeColor = ready == 5 ? AccentColor : MutedColor;
        UseWaitCursor = busy;
    }
    private void SetStatus(string text, Color color) { statusLabel.Text = text; statusLabel.ForeColor = color; }
    private void AppendLog(string message) { log.AppendText(message.TrimEnd() + Environment.NewLine); log.SelectionStart = log.TextLength; log.ScrollToCaret(); }
    private sealed class OperationResult { public GameState Game; public PatchReport Report; }
}

internal sealed class ArtworkSlot : Panel
{
    internal readonly string TargetKey, FriendlyName;
    internal string SourcePath;
    internal bool SelectionValid, Checking;
    internal int Version;
    internal Label FileLabel, StatusLabel;
    private readonly Label titleLabel, dimensionsLabel;
    private readonly Button browseButton, clearButton;
    private readonly bool fairy;
    private bool hovering;
    private Color borderColor = Color.FromArgb(62, 87, 98);
    internal event Action BrowseRequested;
    internal event Action ClearRequested;
    internal event Action<string> FileDropped;

    internal ArtworkSlot(string key, string name, bool isFairy)
    {
        TargetKey = key; FriendlyName = name; fairy = isFairy;
        DoubleBuffered = true; BackColor = OasisPatcherForm.PanelColor; AllowDrop = true;
        titleLabel = OasisPatcherForm.NewLabel(name, OasisPatcherForm.TextColor, 10.5f, FontStyle.Bold);
        FileLabel = OasisPatcherForm.NewLabel("No image selected", OasisPatcherForm.MutedColor, 8.5f, FontStyle.Regular); FileLabel.AutoEllipsis = true;
        dimensionsLabel = OasisPatcherForm.NewLabel(String.Empty, OasisPatcherForm.MutedColor, 8, FontStyle.Regular);
        StatusLabel = OasisPatcherForm.NewLabel(String.Empty, OasisPatcherForm.MutedColor, 8.5f, FontStyle.Regular); StatusLabel.AutoEllipsis = true;
        browseButton = OasisPatcherForm.NewButton("Browse…", false); browseButton.Size = new Size(87, 28); browseButton.Font = new Font("Segoe UI", 8.5f);
        clearButton = OasisPatcherForm.NewButton("Clear", false); clearButton.Size = new Size(87, 25); clearButton.Font = new Font("Segoe UI", 8.5f);
        browseButton.Click += delegate { if (BrowseRequested != null) BrowseRequested(); };
        clearButton.Click += delegate { if (ClearRequested != null) ClearRequested(); };
        Controls.Add(titleLabel); Controls.Add(FileLabel); Controls.Add(dimensionsLabel); Controls.Add(StatusLabel); Controls.Add(browseButton); Controls.Add(clearButton);
        foreach (Control control in new Control[] { this, titleLabel, FileLabel, dimensionsLabel, StatusLabel })
        {
            control.AllowDrop = true; control.DragEnter += OnDragEnter;
            control.DragLeave += delegate { hovering = false; Invalidate(); };
            control.DragDrop += OnDragDrop;
        }
        Resize += delegate { LayoutCard(); };
        DisplayEmpty();
    }
    private void LayoutCard()
    {
        int width = Math.Max(50, ClientSize.Width - 122);
        titleLabel.SetBounds(13, 10, width, 22);
        FileLabel.SetBounds(14, 34, width, 19);
        dimensionsLabel.SetBounds(14, 54, width, 17);
        StatusLabel.SetBounds(14, 73, width, Math.Max(30, ClientSize.Height - 78));
        browseButton.Location = new Point(ClientSize.Width - 100, 13);
        clearButton.Location = new Point(ClientSize.Width - 100, 49);
    }
    internal void SetInteractive(bool enabled)
    {
        Enabled = enabled; browseButton.Enabled = enabled; clearButton.Enabled = enabled && !String.IsNullOrEmpty(SourcePath);
    }
    internal void DisplayEmpty()
    {
        FileLabel.Text = "No image selected"; FileLabel.ForeColor = OasisPatcherForm.MutedColor;
        dimensionsLabel.Text = fairy ? "Only the oasis fairy references use this slot." : "Any filename · WebP format";
        StatusLabel.Text = "Drop one WebP here, or Browse."; StatusLabel.ForeColor = OasisPatcherForm.MutedColor;
        borderColor = Color.FromArgb(62, 87, 98); clearButton.Enabled = false; Invalidate();
    }
    internal void DisplayChecking(string path)
    {
        try { FileLabel.Text = Path.GetFileName(path); } catch (ArgumentException) { FileLabel.Text = path; }
        FileLabel.ForeColor = OasisPatcherForm.TextColor; dimensionsLabel.Text = "Reading selected image…";
        StatusLabel.Text = "Checking this slot…"; StatusLabel.ForeColor = OasisPatcherForm.MutedColor;
        borderColor = Color.FromArgb(112, 165, 192); Invalidate();
    }
    internal void DisplayReady(int width, int height, string notes)
    {
        dimensionsLabel.Text = (width > 0 && height > 0 ? width + " × " + height + " px" : "Loaded · dimensions unavailable") + (fairy ? " · oasis references only" : String.Empty);
        StatusLabel.Text = "✓ Ready · original file bytes preserved";
        StatusLabel.ForeColor = OasisPatcherForm.AccentColor;
        borderColor = OasisPatcherForm.AccentColor; Invalidate();
    }
    internal void DisplayError(string message, int width, int height)
    {
        dimensionsLabel.Text = width > 0 && height > 0 ? width + " × " + height + " px" : "Not ready";
        StatusLabel.Text = message; StatusLabel.ForeColor = OasisPatcherForm.ErrorColor; borderColor = OasisPatcherForm.ErrorColor; Invalidate();
    }
    private void OnDragEnter(object sender, DragEventArgs e)
    {
        string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
        hovering = Enabled && files != null && files.Length == 1;
        e.Effect = hovering ? DragDropEffects.Copy : DragDropEffects.None; Invalidate();
    }
    private void OnDragDrop(object sender, DragEventArgs e)
    {
        hovering = false; Invalidate(); if (!Enabled) return;
        string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files == null || files.Length != 1) return;
        if (FileDropped != null) FileDropped(files[0]);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e); e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (Pen border = new Pen(hovering ? OasisPatcherForm.AccentColor : borderColor, hovering ? 2f : 1f))
        {
            if (String.IsNullOrEmpty(SourcePath) && !hovering) border.DashStyle = DashStyle.Dash;
            e.Graphics.DrawRectangle(border, 1, 1, Math.Max(1, Width - 3), Math.Max(1, Height - 3));
        }
    }
}
