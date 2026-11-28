using System.Text;

namespace PhoneBox.Panel;

/// <summary>SSE reader for /api/stream — same role as Android AgentStream.</summary>
public sealed class AgentStream : IDisposable
{
    private readonly AgentClient _client;
    private readonly Action<string, string> _deliver;
    private readonly object _gate = new();
    private int _generation;
    private bool _running;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public AgentStream(AgentClient client, Action<string, string> deliver)
    {
        _client = client;
        _deliver = deliver;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            var gen = ++_generation;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => LoopAsync(gen, ct), ct);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _running = false;
            ++_generation;
            try { _cts?.Cancel(); } catch { /* ignore */ }
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task LoopAsync(int gen, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Alive(gen))
        {
            var opened = false;
            try
            {
                if (!_client.IsConnected || _client.BaseUrl is null || _client.Token is null)
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    continue;
                }
                using var req = new HttpRequestMessage(HttpMethod.Get, _client.BaseUrl + "/api/stream");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _client.Token);
                req.Headers.TryAddWithoutValidation("X-PhoneBox-Panel", "1");
                using var resp = await _client.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)resp.StatusCode != 200)
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    continue;
                }
                opened = true;
                Dispatch(gen, "open", "{\"route\":\"wifi\"}");
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var eventName = "message";
                var data = new StringBuilder();
                var since = DateTime.UtcNow;
                while (!ct.IsCancellationRequested && Alive(gen))
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;
                    if (line.Length == 0)
                    {
                        if (data.Length > 0) Dispatch(gen, eventName, data.ToString());
                        eventName = "message";
                        data.Clear();
                        // Reconnect periodically like Android Wi-Fi path
                        if ((DateTime.UtcNow - since).TotalSeconds > 60) break;
                    }
                    else if (line.StartsWith("event:", StringComparison.Ordinal))
                        eventName = line[6..].Trim();
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                        data.Append(line[5..].TrimStart());
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { /* reconnect */ }
            finally
            {
                if (opened) Dispatch(gen, "close", "{}");
            }
            if (Alive(gen) && !ct.IsCancellationRequested)
            {
                try { await Task.Delay(opened ? 300 : 2000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private bool Alive(int gen)
    {
        lock (_gate) return _running && gen == _generation;
    }

    private void Dispatch(int gen, string eventName, string data)
    {
        lock (_gate)
        {
            if (!_running || gen != _generation) return;
            try { _deliver(eventName, data); } catch { /* ignore UI errors */ }
        }
    }

    public void Dispose() => Stop();
}
