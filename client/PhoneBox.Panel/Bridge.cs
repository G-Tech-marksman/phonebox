using System.Runtime.InteropServices;
using System.Text.Json;

namespace PhoneBox.Panel;

/// <summary>
/// Host object exposed as window.Android (via injected shim) — mirrors MainActivity.Bridge stubs
/// that the panel JS expects. Phone-only features no-op safely on desktop.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDual)]
[Guid("A7C3E9F1-2B4D-4E6F-8A1C-9D0E5B7F3A21")]
public class Bridge
{
    private readonly Func<string> _key;
    private readonly PairingStore _store;
    private readonly AgentClient _client;
    private readonly Action _openManualPair;
    private readonly Action<string> _onSelectPc;
    private readonly string _version;

    public Bridge(
        Func<string> key,
        PairingStore store,
        AgentClient client,
        Action openManualPair,
        Action<string> onSelectPc,
        string version)
    {
        _key = key;
        _store = store;
        _client = client;
        _openManualPair = openManualPair;
        _onSelectPc = onSelectPc;
        _version = version;
    }

    private bool Ok(string key) => key == _key();

    public void trackpad(string key, string type, double dx, double dy, double delta)
    {
        if (!Ok(key)) return;
        var valid = new HashSet<string>(StringComparer.Ordinal)
        {
            "move", "click", "rightClick", "mousedown", "mouseup", "scroll", "hscroll",
            "swipe3up", "swipe3down", "swipe3left", "swipe3right",
            "swipe4up", "swipe4down", "swipe4left", "swipe4right", "spread", "pinch",
        };
        if (!valid.Contains(type)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var json = JsonSerializer.Serialize(new
                {
                    type,
                    dx = double.IsFinite(dx) ? dx : 0,
                    dy = double.IsFinite(dy) ? dy : 0,
                    delta = double.IsFinite(delta) ? delta : 0,
                });
                await _client.ProxyAsync("POST", "/api/trackpad",
                    System.Text.Encoding.UTF8.GetBytes(json), "application/json").ConfigureAwait(false);
            }
            catch { /* ignore */ }
        });
    }

    public void setLanguage(string key, string tag) { _ = Ok(key); }

    public void setBrightness(string key, double value) { _ = Ok(key); }

    public void haptic(string key) { _ = Ok(key); }

    public void buzz(string key, string pattern) { _ = Ok(key); }

    public void setStandby(string key, string mode, int graceSec) { _ = Ok(key); }

    public string battery(string key)
    {
        if (!Ok(key)) return "{}";
        return """{"level":-1,"plugged":true,"temp":0,"source":"ac","usb":null}""";
    }

    public string transport(string key) => Ok(key) ? "wifi" : "";

    public void setVolumeKeys(string key, bool enabled) { _ = Ok(key); }

    public bool is24Hour(string key) => true;

    public string sensors(string key) => Ok(key) ? """{"light":false,"proximity":false}""" : "{}";

    public void setPinned(string key, bool on) { _ = Ok(key); }

    public string pcs(string key) => Ok(key) ? _store.PcsJson() : "[]";

    public void selectPc(string key, string id)
    {
        if (!Ok(key) || !_store.Select(id)) return;
        _onSelectPc(id);
    }

    public void forgetPc(string key, string id)
    {
        if (!Ok(key)) return;
        _store.Forget(id);
    }

    public bool canWake(string key) => false;

    public bool wakePc(string key, string id) => false;

    public void setOrientation(string key, string mode) { _ = Ok(key); }

    public void setHomeScreen(string key, bool on) { _ = Ok(key); }

    public string version(string key) => Ok(key) ? _version : "";

    public bool canListen(string key) => false;

    public int listen(string key, string lang, bool offline) => 0;

    public void stopListening(string key, int id) { _ = Ok(key); }

    public void cancelListening(string key, int id) { _ = Ok(key); }

    public void openManualPair(string key)
    {
        if (!Ok(key)) return;
        _openManualPair();
    }
}
