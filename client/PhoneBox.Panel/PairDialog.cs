namespace PhoneBox.Panel;

/// <summary>
/// Manual connect — same idea as Android: paste pair link and/or type host + port
/// (LAN, VPN, public hostname), fingerprint, and one-time code. Also "Update host/port"
/// for an already-paired agent without a new code.
/// </summary>
public sealed class PairDialog : Form
{
    private readonly TextBox _link;
    private readonly TextBox _host;
    private readonly NumericUpDown _port;
    private readonly TextBox _fp;
    private readonly TextBox _code;
    private readonly TextBox _name;
    private readonly Label _status;
    private readonly PairingStore _store;

    public enum OutcomeKind { Pair, UpdateEndpoint }

    public OutcomeKind Outcome { get; private set; } = OutcomeKind.Pair;
    public PairLink.Link? Result { get; private set; }
    public string? UpdatedFingerprint { get; private set; }

    public PairDialog(PairingStore store, PairingStore.Pc? prefill = null)
    {
        _store = store;
        Text = "Connect to PhoneBox agent";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(540, 480);
        Font = new Font("Segoe UI", 9.75f);

        var intro = new Label
        {
            AutoSize = false,
            Location = new Point(16, 12),
            Size = new Size(508, 56),
            Text =
                "Paste a phonebox://pair link from the agent Settings page, and/or type the host and port " +
                "you can reach from here (LAN IP, VPN address, or public hostname). Same claim protocol as Android.",
        };
        Controls.Add(intro);

        Controls.Add(new Label { Text = "Pair link (optional if you fill the fields)", Location = new Point(16, 72), AutoSize = true });
        _link = new TextBox
        {
            Location = new Point(16, 94),
            Size = new Size(420, 56),
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            PlaceholderText = "phonebox://pair?v=1&fp=…&port=1766&h=192.168.…&c=…&pc=…",
        };
        Controls.Add(_link);
        var paste = new Button
        {
            Text = "Paste",
            Location = new Point(444, 94),
            Size = new Size(80, 56),
        };
        paste.Click += (_, _) =>
        {
            try
            {
                if (Clipboard.ContainsText())
                    _link.Text = Clipboard.GetText().Trim();
            }
            catch { /* clipboard busy */ }
        };
        Controls.Add(paste);

        var or = new Label
        {
            Text = "Host + port (required for remote / VPN — overrides the link’s address when both are set)",
            Location = new Point(16, 158),
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
        };
        Controls.Add(or);

        Controls.Add(new Label { Text = "Host / IP / hostname", Location = new Point(16, 186), AutoSize = true });
        _host = new TextBox
        {
            Location = new Point(16, 208),
            Size = new Size(320, 27),
            PlaceholderText = "192.168.1.10  or  pc.example.com  or  100.x.y.z",
        };
        Controls.Add(_host);

        Controls.Add(new Label { Text = "Port", Location = new Point(350, 186), AutoSize = true });
        _port = new NumericUpDown
        {
            Location = new Point(350, 208),
            Size = new Size(80, 27),
            Minimum = 1,
            Maximum = 65535,
            Value = 1766,
        };
        Controls.Add(_port);

        Controls.Add(new Label { Text = "Fingerprint (64 hex) — from Settings › Wi-Fi", Location = new Point(16, 246), AutoSize = true });
        _fp = new TextBox
        {
            Location = new Point(16, 268),
            Size = new Size(508, 27),
            PlaceholderText = "sha256 of agent TLS cert (shown next to the QR)",
        };
        Controls.Add(_fp);

        Controls.Add(new Label { Text = "One-time code", Location = new Point(16, 306), AutoSize = true });
        _code = new TextBox { Location = new Point(16, 328), Size = new Size(240, 27) };
        Controls.Add(_code);

        Controls.Add(new Label { Text = "Name (optional)", Location = new Point(270, 306), AutoSize = true });
        _name = new TextBox
        {
            Location = new Point(270, 328),
            Size = new Size(254, 27),
            PlaceholderText = "Office PC",
        };
        Controls.Add(_name);

        _status = new Label
        {
            Location = new Point(16, 368),
            Size = new Size(508, 36),
            ForeColor = Color.Firebrick,
            Text = "",
        };
        Controls.Add(_status);

        var cancel = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(250, 420),
            Size = new Size(80, 32),
        };
        var update = new Button
        {
            Text = "Update host/port",
            Location = new Point(340, 420),
            Size = new Size(110, 32),
        };
        update.Click += (_, _) => TryUpdateEndpoint();
        var ok = new Button
        {
            Text = "Connect",
            Location = new Point(460, 420),
            Size = new Size(80, 32),
        };
        ok.Click += (_, _) => TryPair();
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.Add(cancel);
        Controls.Add(update);
        Controls.Add(ok);

        if (prefill is not null)
        {
            _host.Text = prefill.Hosts.FirstOrDefault() ?? "";
            _port.Value = Math.Clamp(prefill.Port, 1, 65535);
            _fp.Text = prefill.Id;
            _name.Text = prefill.Name;
        }
    }

    private PairLink.Link? ResolvePairing()
    {
        var pasted = PairLink.Parse(_link.Text);
        var host = _host.Text.Trim();
        var port = (int)_port.Value;
        if (pasted is not null)
        {
            IReadOnlyList<string>? overrideHosts = PairLink.IsAllowedHost(host) ? [host] : null;
            // Port always comes from the numeric field when the user edited it; Android uses typed port when present.
            return pasted.WithEndpoint(overrideHosts, port);
        }
        if (string.IsNullOrWhiteSpace(host)) return null;
        return PairLink.FromFields(host, port, _fp.Text, _code.Text, _name.Text);
    }

    private void TryPair()
    {
        _status.Text = "";
        var link = ResolvePairing();
        if (link is null)
        {
            _status.Text = "Need a valid pair link, or host + port + 64-char fingerprint + one-time code.";
            return;
        }
        Outcome = OutcomeKind.Pair;
        Result = link;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void TryUpdateEndpoint()
    {
        _status.Text = "";
        var host = _host.Text.Trim();
        var port = (int)_port.Value;
        var fp = _fp.Text.Trim();
        if (string.IsNullOrEmpty(fp))
            fp = PairLink.Parse(_link.Text)?.Fingerprint ?? "";
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(fp))
        {
            _status.Text = "Update needs host, port, and fingerprint (of an already-paired agent).";
            return;
        }
        if (!_store.UpdateEndpoint(fp, [host], port))
        {
            _status.Text = "No stored pairing for that fingerprint. Use Connect with a one-time code first.";
            return;
        }
        Outcome = OutcomeKind.UpdateEndpoint;
        UpdatedFingerprint = fp.ToLowerInvariant();
        Result = null;
        DialogResult = DialogResult.OK;
        Close();
    }
}
