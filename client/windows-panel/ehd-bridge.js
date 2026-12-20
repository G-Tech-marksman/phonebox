/**
 * PhoneBox Panel bridge — routes PhoneBox www /agent/* calls through our
 * Go reverse proxy (Bearer + TLS pin), same role as PhoneBox.Panel Bridge.agentProxy.
 * Expects ?sid=<phoneboxSessionId> on the page URL.
 */
(function () {
  try {
    var params = new URLSearchParams(location.search);
    var sid = params.get('sid') || '';
    if (!/^\d+$/.test(sid)) return;

    window.__phoneboxKey = 'ehd';
    window.__ehdSid = sid;

    function noop() {}
    window.Android = {
      battery: function () { return '{"level":-1,"plugged":true,"temp":0,"source":"ac","usb":null}'; },
      transport: function () { return 'wifi'; },
      pcs: function () { return '[]'; },
      version: function () { return 'PhoneBox-Panel'; },
      is24Hour: function () { return true; },
      sensors: function () { return '{"light":false,"proximity":false}'; },
      canListen: function () { return false; },
      listen: function () { return 0; },
      stopListening: noop,
      cancelListening: noop,
      canWake: function () { return false; },
      wakePc: function () { return false; },
      selectPc: noop,
      forgetPc: noop,
      openManualPair: noop,
      setLanguage: noop,
      setBrightness: noop,
      haptic: noop,
      buzz: noop,
      setStandby: noop,
      setVolumeKeys: noop,
      setPinned: noop,
      setOrientation: noop,
      setHomeScreen: noop,
      trackpad: noop,
      checkAppUpdate: noop,
      downloadAppUpdate: noop,
      agentProxy: function () {
        return JSON.stringify({ status: 502, ct: 'application/json', body: '{"error":"use fetch proxy"}', b64: false });
      },
    };

    var origFetch = window.fetch.bind(window);
    window.fetch = function (input, init) {
      try {
        var url = typeof input === 'string' ? input : (input && input.url) || '';
        var u = new URL(url, location.href);
        if (u.pathname.indexOf('/agent/') === 0) {
          var rest = u.pathname.slice('/agent'.length) + u.search;
          return origFetch('/api/phonebox/agent/' + sid + rest, init || {});
        }
      } catch (e) { /* fall through */ }
      return origFetch(input, init);
    };
  } catch (e) {
    try { console.error('ehd-bridge', e); } catch (_) {}
  }
})();
