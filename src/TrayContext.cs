using System.ComponentModel;
using System.Text.Json;

namespace GitAutoSync;

/// <summary>
/// Provides the WinForms application context for Git Auto Sync's tray-only UI.
/// </summary>
/// <remarks>
/// <para>
/// Pass this context to <see cref="Application.Run(ApplicationContext)"/> to handle tray clicks
/// and timer ticks without a main window.
/// </para>
/// <para>
/// Use this context on the WinForms UI thread. Choosing Exit ends the message loop
/// immediately when idle, or after the active sync finishes.
/// </para>
/// </remarks>
internal sealed class TrayContext : ApplicationContext
{
    /// <summary>
    /// Sync handler to perform task
    /// </summary>
    private readonly GitSync _sync;

    /// <summary>
    /// Local storage path for persistance
    /// </summary>
    private readonly string _statePath;

    /// <summary>
    /// UI timer to perform task.
    /// </summary>
    /// <remarks>
    /// 1000ms * 60 * 5 -> 5 minutes
    /// </remarks>
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5 * 60 * 1000 };

    // MENU elements
    private readonly ContextMenuStrip _menu = new();
    private readonly NotifyIcon _icon = new();
    private readonly Icon _normalIcon = new(typeof(TrayContext), "git-auto-sync.ico");
    private readonly ToolStripLabel _activity = new();
    private readonly ToolStripLabel _lastPush = new();
    private readonly ToolStripMenuItem _pushDetails = new("Last push details...");
    private readonly ToolStripMenuItem _errorDetails = new("Last error...");
    private readonly ToolStripMenuItem _syncNow = new("Sync now");
    private readonly ToolStripMenuItem _pause = new();
    private SyncStatus _status = new();
    private string? _storageError;
    private bool _syncIsRunning;
    private bool _exiting;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrayContext"/> class.
    /// </summary>
    /// <param name="sync">
    /// The Git runner for the configured repository, remote, and branch.
    /// </param>
    /// <param name="statePath">
    /// The path to the JSON file that stores the last push, last error, and pause state.
    /// </param>
    /// <remarks>
    /// Restores the saved state before showing the tray icon. When unpaused, the first automatic
    /// sync runs after five minutes; choosing Sync now can run it sooner.
    /// </remarks>
    internal TrayContext(GitSync sync, string statePath)
    {
        // Sync handler
        _sync = sync;

        // Local storage path
        _statePath = statePath;

        try
        {
            // Read current state data on startup
            _status = JsonSerializer.Deserialize<SyncStatus>(File.ReadAllText(statePath))
                ?? throw new JsonException("Saved status is empty.");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // First launch for this target.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _storageError = $"Could not load saved status: {error.Message}";
        }

        // Show the previous error detail
        _errorDetails.Click += (_, _) => MessageBox.Show(
            string.Join("\n\n", new[] { _status.LastError, _storageError }.OfType<string>()),
            "Git Auto Sync", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        _pushDetails.Click += (_, _) => ShowPushDetails();

        // Setup on-click events
        _syncNow.Click += async (_, _) => await SyncAsync();
        _pause.Click += (_, _) => TogglePause();

        // Expose a way to exit the process
        var exit = new ToolStripMenuItem("Exit");
        exit.Click += (_, _) =>
        {
            _exiting = true;
            _timer.Stop();

            if (_syncIsRunning)
                UpdateTray();
            else
                ExitThread();
        };

        _menu.Items.AddRange(
            [
                _activity,
                _lastPush,
                _pushDetails,
                _errorDetails,
                new ToolStripSeparator(),
                _syncNow,
                _pause,
                exit]);

        _icon.ContextMenuStrip = _menu;

        UpdateTray();

        _icon.Visible = true;
        _timer.Tick += async (_, _) => await SyncAsync();

        if (!_status.Paused)
            _timer.Start();
    }

    /// <summary>
    /// Runs a sync requested by the timer or the tray menu and records its outcome.
    /// </summary>
    /// <remarks>
    /// Skips the request if a sync is already running, syncing is paused, or the app is exiting.
    /// Gives Git up to two minutes before requesting cancellation.
    /// Advances the last-push timestamp only when Git reports a remote branch update.
    /// </remarks>
    private async Task SyncAsync()
    {
        if (_syncIsRunning || _status.Paused || _exiting)
            return;

        _syncIsRunning = true;
        UpdateTray();

        // In case something bad happens, don't allow the sync to run for more than 2 min
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        try
        {
            var (pushed, warning, files) = await _sync.RunAsync(timeout.Token);
            _status = _status with
            {
                LastPush = pushed ? DateTimeOffset.Now : _status.LastPush,
                LastPushFiles = pushed ? files : _status.LastPushFiles,
                LastError = warning
            };
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            _status = _status with { LastError = "Sync timed out after two minutes." };
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            _status = _status with { LastError = error.Message };
        }
        finally
        {
            SaveStatus();
            _syncIsRunning = false;
            if (_exiting)
                ExitThread();
            else
                UpdateTray();
        }
    }

    /// <summary>
    /// Pauses or resumes future syncs and saves the setting without interrupting an active sync.
    /// </summary>
    private void TogglePause()
    {
        _status = _status with { Paused = !_status.Paused };
        _timer.Enabled = !_status.Paused;

        SaveStatus();
        UpdateTray();
    }

    /// <summary>
    /// Persists the tray state and records any storage error for display in the tray menu.
    /// </summary>
    private void SaveStatus()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);

            // Write the replacement first so a failed write leaves the previous status intact.
            string temporaryPath = _statePath + ".tmp";

            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_status));
            File.Move(temporaryPath, _statePath, overwrite: true);
            _storageError = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _storageError = $"Could not save status: {error.Message}";
        }
    }

    private void UpdateTray()
    {
        bool hasError = _status.LastError is not null || _storageError is not null;
        string activity = _exiting ? "Exiting after current sync"
            : _syncIsRunning ? "Syncing"
            : _status.Paused ? "Paused"
            : hasError ? "Needs attention"
            : "Ready";
        _activity.Text = activity;
        _lastPush.Text = $"Last push: {_status.LastPush?.ToLocalTime().ToString("g") ?? "None recorded"}";
        _pushDetails.Visible = _status.LastPushFiles is not null;
        _errorDetails.Visible = hasError;
        _syncNow.Enabled = !_syncIsRunning && !_status.Paused && !_exiting;
        _pause.Text = _status.Paused ? "Resume" : "Pause";
        _pause.Enabled = !_exiting;
        _icon.Icon = hasError ? SystemIcons.Warning : _normalIcon;
        _icon.Text = $"Git Auto Sync - {activity}";
    }

    private void ShowPushDetails()
    {
        if (_status.LastPushFiles is not { } paths)
            return;

        if (paths.Length == 0)
        {
            MessageBox.Show("The latest pushed commit did not change any files.",
                "Last push details", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var dialog = new Form
        {
            Text = "Files changed in the latest pushed commit",
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(560, 320)
        };
        var files = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
        files.Items.AddRange(paths);
        var close = new Button { Text = "Close", Dock = DockStyle.Bottom, DialogResult = DialogResult.Cancel };
        dialog.Controls.Add(files);
        dialog.Controls.Add(close);
        dialog.CancelButton = close;
        dialog.ShowDialog();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _icon.Dispose();
            _normalIcon.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }
}