namespace PhoneBox.Panel;

/// <summary>Modal Check / Download UI with a progress bar for Panel self-update.</summary>
internal sealed class UpdateDialog : Form
{
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Top, Height = 48, Padding = new Padding(4) };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 22, Minimum = 0, Maximum = 100, Style = ProgressBarStyle.Continuous };
    private readonly Label _pct = new() { AutoSize = true, Text = "0%", Padding = new Padding(4, 8, 4, 0) };
    private readonly Button _check = new() { Text = "Check", Width = 100, Height = 32 };
    private readonly Button _download = new() { Text = "Download && update", Width = 150, Height = 32, Enabled = false };
    private readonly Button _close = new() { Text = "Close", Width = 90, Height = 32 };
    private PanelUpdater.Offer? _offer;
    private CancellationTokenSource? _cts;

    public UpdateDialog()
    {
        Text = "PhoneBox Panel updates";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Width = 460;
        Height = 220;
        ShowInTaskbar = false;

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 48,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(8),
        };
        buttons.Controls.Add(_close);
        buttons.Controls.Add(_download);
        buttons.Controls.Add(_check);

        var mid = new System.Windows.Forms.Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 8, 12, 8) };
        mid.Controls.Add(_pct);
        mid.Controls.Add(_bar);

        Controls.Add(mid);
        Controls.Add(_status);
        Controls.Add(buttons);

        _status.Text =
            $"Current version: {PanelUpdater.CurrentVersion}\n" +
            "Checks the fork downloads channel. Applying an update clears all Panel sessions — Backup first if needed.";
        _check.Click += async (_, _) => await CheckAsync();
        _download.Click += async (_, _) => await DownloadAsync();
        _close.Click += (_, _) =>
        {
            _cts?.Cancel();
            Close();
        };
        FormClosing += (_, _) => _cts?.Cancel();
    }

    private async Task CheckAsync()
    {
        _check.Enabled = false;
        _download.Enabled = false;
        _offer = null;
        _bar.Value = 0;
        _pct.Text = "0%";
        _status.Text = "Checking GitHub…";
        try
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            var offer = await PanelUpdater.CheckAsync(_cts.Token);
            if (offer is null)
            {
                _status.Text = $"Up to date ({PanelUpdater.CurrentVersion}), or no Panel EXE found on GitHub.";
                return;
            }
            _offer = offer;
            _status.Text = $"Update available: {PanelUpdater.CurrentVersion} → {offer.Version}\n{offer.FileName}";
            _download.Enabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _status.Text = "Check failed: " + ex.Message;
        }
        finally
        {
            _check.Enabled = true;
        }
    }

    private async Task DownloadAsync()
    {
        if (_offer is null) return;
        _check.Enabled = false;
        _download.Enabled = false;
        _close.Enabled = false;
        _bar.Value = 0;
        _pct.Text = "0%";
        _status.Text = $"Downloading {_offer.FileName}…";
        try
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            var progress = new Progress<int>(p =>
            {
                if (IsDisposed) return;
                _bar.Value = Math.Clamp(p, 0, 100);
                _pct.Text = p + "%";
                _status.Text = $"Downloading {_offer.FileName}… {p}%";
            });
            await PanelUpdater.DownloadAndScheduleSwapAsync(_offer, progress, _cts.Token);
            // Sessions are cleared on update (pairing file deleted); use Backup / Restore first if needed.
            PairingStore.DeleteStoreFile();
            _bar.Value = 100;
            _pct.Text = "100%";
            _status.Text = "Download complete. Sessions cleared. Restarting to apply the update…";
            await Task.Delay(600);
            Application.Exit();
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Cancelled.";
            _check.Enabled = true;
            _download.Enabled = _offer is not null;
            _close.Enabled = true;
        }
        catch (Exception ex)
        {
            _status.Text = "Update failed: " + ex.Message;
            _check.Enabled = true;
            _download.Enabled = _offer is not null;
            _close.Enabled = true;
        }
    }
}
