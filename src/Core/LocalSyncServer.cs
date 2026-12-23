using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MiniNotion;

/// <summary>
/// Ultra-lightweight, zero-dependency local HTTP + SSE server using TcpListener.
/// Requires NO administrator privileges on Windows. Uses 0 MB when stopped.
/// </summary>
public sealed class LocalSyncServer : IDisposable
{
    private readonly NoteStore _store;
    private readonly Action<string>? _onRemoteSaved;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<Guid, StreamWriter> _sseClients = new();
    private string _token = string.Empty;
    private const int MaxBodyBytes = 5 * 1024 * 1024;

    public bool IsRunning => _listener is not null;
    public int Port { get; private set; }
    public string LocalUrl { get; private set; } = string.Empty;

    public LocalSyncServer(NoteStore store, Action<string>? onRemoteSaved = null)
    {
        _store = store;
        _onRemoteSaved = onRemoteSaved;
    }

    public string Start(int port = 8787)
    {
        if (IsRunning) return LocalUrl;

        Port = port;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();

        string ip = GetLocalIPv4();
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        LocalUrl = $"http://{ip}:{port}/?token={_token}";

        _ = AcceptLoopAsync(_cts.Token);
        return LocalUrl;
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;

        foreach (var kv in _sseClients)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _sseClients.Clear();
        _cts?.Dispose();
        _cts = null;
    }

    public void NotifyChanged(string title)
    {
        if (_sseClients.IsEmpty) return;
        string payload = $"data: {title}\n\n";
        foreach (var kv in _sseClients)
        {
            try
            {
                kv.Value.Write(payload);
                kv.Value.Flush();
            }
            catch
            {
                _sseClients.TryRemove(kv.Key, out var dead);
                try { dead?.Dispose(); } catch { }
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch { break; }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var stream = client.GetStream();
            string? requestLine = await ReadAsciiLineAsync(stream, ct);
            if (string.IsNullOrEmpty(requestLine)) return;

            string[] parts = requestLine.Split(' ');
            if (parts.Length < 2) return;
            string method = parts[0];
            string rawPath = parts[1];

            int contentLength = 0;
            string? headerLine;
            while (!string.IsNullOrEmpty(headerLine = await ReadAsciiLineAsync(stream, ct)))
            {
                if (headerLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(headerLine.AsSpan(15).Trim(), out int len))
                {
                    contentLength = len;
                }
            }

            string path = rawPath;
            string query = string.Empty;
            int qIdx = rawPath.IndexOf('?');
            if (qIdx >= 0)
            {
                path = rawPath[..qIdx];
                query = rawPath[(qIdx + 1)..];
            }

            if (path.StartsWith("/api/", StringComparison.Ordinal))
            {
                string reqToken = GetQueryParam(query, "token");
                if (!IsValidToken(reqToken))
                {
                    await WriteResponseAsync(stream, "403 Forbidden", "text/plain; charset=utf-8", "forbidden", ct);
                    return;
                }
            }

            if (method == "GET" && path == "/api/events")
            {
                var sseHeader = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: keep-alive\r\n\r\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(sseHeader), ct);
                var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true);
                var id = Guid.NewGuid();
                _sseClients[id] = writer;
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch { }
                finally
                {
                    _sseClients.TryRemove(id, out _);
                    writer.Dispose();
                }
                return;
            }

            if (method == "GET" && path == "/api/pages")
            {
                string json = JsonSerializer.Serialize(_store.ListTitles());
                await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct);
                return;
            }

            if (method == "GET" && path == "/api/page")
            {
                string title = GetQueryParam(query, "title");
                string text = string.IsNullOrEmpty(title) ? string.Empty : _store.Load(title);
                await WriteResponseAsync(stream, "200 OK", "text/plain; charset=utf-8", text, ct);
                return;
            }

            if (method == "POST" && path == "/api/page")
            {
                if (contentLength < 0 || contentLength > MaxBodyBytes)
                {
                    await WriteResponseAsync(stream, "413 Payload Too Large", "text/plain; charset=utf-8", "too large", ct);
                    return;
                }
                string title = GetQueryParam(query, "title");
                byte[] bodyBuf = new byte[contentLength];
                int readTotal = 0;
                while (readTotal < contentLength)
                {
                    int r = await stream.ReadAsync(bodyBuf.AsMemory(readTotal, contentLength - readTotal), ct);
                    if (r == 0) break;
                    readTotal += r;
                }
                string text = Encoding.UTF8.GetString(bodyBuf, 0, readTotal);
                if (!string.IsNullOrEmpty(title))
                {
                    _store.Save(title, text.AsSpan());
                    _onRemoteSaved?.Invoke(title);
                    NotifyChanged(title);
                }
                await WriteResponseAsync(stream, "200 OK", "text/plain; charset=utf-8", "ok", ct);
                return;
            }

            await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", MobileHtml, ct);
        }
        catch { }
        finally { client.Dispose(); }
    }

    private static async Task<string?> ReadAsciiLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder(64);
        byte[] one = new byte[1];
        while (true)
        {
            int r = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (r == 0) return sb.Length > 0 ? sb.ToString() : null;
            char c = (char)one[0];
            if (c == '\n') return sb.ToString();
            if (c != '\r') sb.Append(c);
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, string body, CancellationToken ct)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        string header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        byte[] headerBytes = Encoding.UTF8.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct);
        await stream.WriteAsync(bodyBytes, ct);
    }

    private bool IsValidToken(string provided)
    {
        if (string.IsNullOrEmpty(_token) || provided.Length != _token.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(provided),
            Encoding.ASCII.GetBytes(_token));
    }

    private static string GetQueryParam(string query, string key)
    {
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0 && string.Equals(pair[..eq], key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return string.Empty;
    }

    private static string GetLocalIPv4()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint ep) return ep.Address.ToString();
        }
        catch { }
        return "127.0.0.1";
    }

    public void Dispose() => Stop();

    private const string MobileHtml = """
        <!doctype html><html lang="ko"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>MiniNotion Live</title>
        <style>
        *{box-sizing:border-box}body{margin:0;font-family:system-ui,sans-serif;background:#191919;color:#e6e6e6;display:flex;flex-direction:column;height:100dvh}
        header{display:flex;gap:6px;padding:8px 10px;background:#202020;border-bottom:1px solid #333;align-items:center}
        select,button{background:#2c2c2c;color:#e6e6e6;border:1px solid #3f3f3f;border-radius:6px;padding:6px 10px;font-size:13px}
        select{flex:1;min-width:0}
        button.active{background:#404040;border-color:#666}
        textarea,#pv{flex:1;width:100%;background:#191919;color:#e6e6e6;border:0;padding:14px;font-size:15px;line-height:1.6;outline:none;resize:none;overflow-y:auto}
        #pv{display:none}#pv h1{font-size:24px;margin:10px 0 6px}#pv h2{font-size:20px;margin:10px 0 6px}#pv h3{font-size:17px;margin:8px 0 4px}
        #pv code{background:#2a2a2a;padding:1px 5px;border-radius:4px;font-family:monospace}
        #pv pre{background:#2a2a2a;padding:10px;border-radius:6px;overflow-x:auto}
        #pv blockquote{border-left:3px solid #555;margin:6px 0;padding-left:10px;color:#aaa}
        #pv hr{border:0;border-top:1px solid #333;margin:12px 0}
        #pv a{color:#61afef}#st{font-size:11px;color:#888;white-space:nowrap}
        </style></head><body>
        <header>
          <select id="sel"></select>
          <button id="mEdit" class="active">편집</button>
          <button id="mPrev">보기</button>
          <button id="save">저장</button>
          <span id="st">연결됨</span>
        </header>
        <textarea id="ed" placeholder="메모 로딩..."></textarea>
        <div id="pv"></div>
        <script>
        const sel=document.getElementById('sel'),ed=document.getElementById('ed'),pv=document.getElementById('pv'),st=document.getElementById('st');
        const mEdit=document.getElementById('mEdit'),mPrev=document.getElementById('mPrev');
        let cur='';
        function esc(s){return s.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');}
        function renderMd(md){
          const lines=md.split(/\r?\n/);let html='',inCode=false;
          for(const raw of lines){
            if(raw.trim().startsWith('```')){html+=inCode?'</code></pre>':'<pre><code>';inCode=!inCode;continue;}
            if(inCode){html+=esc(raw)+'\n';continue;}
            let l=esc(raw);
            if(/^---+$/.test(l.trim())){html+='<hr>';continue;}
            const hm=l.match(/^(#{1,6})\s+(.*)$/);if(hm){html+=`<h${hm[1].length}>${inl(hm[2])}</h${hm[1].length}>`;continue;}
            const cm=l.match(/^[-*]\s+\[([ xX])\]\s+(.*)$/);if(cm){const ck=cm[1].trim()?'checked':'';html+=`<div><input type="checkbox" ${ck} disabled> ${inl(cm[2])}</div>`;continue;}
            const lm=l.match(/^[-*]\s+(.*)$/);if(lm){html+=`<div>• ${inl(lm[1])}</div>`;continue;}
            if(l.startsWith('&gt; ')){html+=`<blockquote>${inl(l.slice(5))}</blockquote>`;continue;}
            html+=l.trim()?`<div>${inl(l)}</div>`:'<br>';
          }
          return html;
        }
        function inl(s){
          return s.replace(/`([^`]+)`/g,'<code>$1</code>')
            .replace(/\*\*([^*]+)\*\*/g,'<b>$1</b>')
            .replace(/\*([^*]+)\*/g,'<i>$1</i>')
            .replace(/~~([^~]+)~~/g,'<s>$1</s>')
            .replace(/\[([^\]]+)\]\((https?:[^)]+)\)/g,'<a href="$2" target="_blank">$1</a>');
        }
        mEdit.onclick=()=>{ed.style.display='block';pv.style.display='none';mEdit.classList.add('active');mPrev.classList.remove('active');};
        mPrev.onclick=()=>{pv.innerHTML=renderMd(ed.value);ed.style.display='none';pv.style.display='block';mPrev.classList.add('active');mEdit.classList.remove('active');};
        const tk=new URLSearchParams(location.search).get('token')||'';
        const qtk='token='+encodeURIComponent(tk);
        async function loadList(pick){
          const list=await (await fetch('/api/pages?'+qtk)).json();
          sel.textContent='';
          for(const t of list){const o=document.createElement('option');o.value=t;o.textContent=t;sel.appendChild(o);}
          if(pick&&list.includes(pick))sel.value=pick;
          else if(cur&&list.includes(cur))sel.value=cur;
          if(sel.value)loadPage(sel.value);
        }
        async function loadPage(t){
          cur=t;ed.value=await (await fetch('/api/page?'+qtk+'&title='+encodeURIComponent(t))).text();
          if(pv.style.display==='block')pv.innerHTML=renderMd(ed.value);
          st.textContent='동기화됨';
        }
        sel.onchange=()=>loadPage(sel.value);
        document.getElementById('save').onclick=async()=>{
          if(!cur)return;st.textContent='저장 중';
          const res=await fetch('/api/page?'+qtk+'&title='+encodeURIComponent(cur),{method:'POST',headers:{'Content-Type':'text/plain; charset=utf-8'},body:ed.value});
          st.textContent=res.ok?'저장됨':'오류';
        };
        const es=new EventSource('/api/events?'+qtk);
        es.onmessage=e=>{if(e.data===cur)loadPage(cur);else loadList();};
        es.onerror=()=>st.textContent='재연결 중';
        loadList();
        </script></body></html>
        """;
}
