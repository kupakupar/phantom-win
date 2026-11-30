using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Fixture.WebView2;

/// <summary>
/// 轻量本地回环 (<c>127.0.0.1</c>) 验证页服务器：
/// 提供主页（按钮/输入框/密码框/复选框/下拉框）、同源子页面与跨域测试页链接，
/// 供 Wave 2 实机 WebView2 与 SiteAllowlistGuard 集成验证。
/// </summary>
internal sealed class LocalLoopbackSiteServer : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _disposed;

    public LocalLoopbackSiteServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUri = new Uri($"http://127.0.0.1:{Port}/");
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }

    public Uri BaseUri { get; }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = HandleClientAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

                string? requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(ct).ConfigureAwait(false)))
                {
                    // 读取直到请求头结束空行
                }

                string path = "/";
                string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    path = parts[1];
                }

                (int statusCode, string statusText, string contentType, string body) = BuildRouteResponse(path);
                byte[] bodyBytes = Utf8NoBom.GetBytes(body);
                string header =
                    $"HTTP/1.1 {statusCode} {statusText}\r\n" +
                    $"Content-Type: {contentType}; charset=utf-8\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n\r\n";
                byte[] headerBytes = Encoding.ASCII.GetBytes(header);

                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private (int StatusCode, string StatusText, string ContentType, string Body) BuildRouteResponse(string rawPath)
    {
        int queryIdx = rawPath.IndexOf('?');
        string path = queryIdx >= 0 ? rawPath[..queryIdx] : rawPath;

        if (string.Equals(path, "/sub", StringComparison.OrdinalIgnoreCase))
        {
            return (200, "OK", "text/html", SubPageHtml);
        }

        if (string.Equals(path, "/blocked-target", StringComparison.OrdinalIgnoreCase))
        {
            return (200, "OK", "text/html", BlockedTargetHtml);
        }

        return (200, "OK", "text/html", HomePageHtml);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch
        {
        }

        try
        {
            _acceptLoop.Wait(TimeSpan.FromMilliseconds(500));
        }
        catch
        {
        }

        _cts.Dispose();
    }

    private const string HomePageHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8" />
  <title>PhantomWin WebView2 Fixture</title>
  <style>
    body { font-family: "Microsoft YaHei UI", sans-serif; margin: 16px; background: #ffffff; color: #111111; }
    .row { display: flex; align-items: center; gap: 12px; margin-bottom: 12px; flex-wrap: wrap; }
    button { padding: 6px 14px; font-size: 14px; }
    input[type="text"], input[type="password"], select { padding: 5px 8px; font-size: 14px; min-width: 220px; }
    #nav-bar { margin-top: 16px; padding-top: 12px; border-top: 1px solid #d0d7de; }
  </style>
</head>
<body>
  <h2 id="page-heading">WebView2 验证页</h2>
  <div class="row">
    <button id="btn-submit" type="button" aria-label="提交">提交</button>
    <span id="txt-count">count:0</span>
    <button id="btn-delete" type="button" aria-label="删除">删除</button>
    <span id="txt-action-status">action:ready</span>
  </div>
  <div class="row">
    <label for="txt-input">输入框:</label>
    <input id="txt-input" type="text" aria-label="输入框" placeholder="请输入文本" />
    <span id="txt-input-mirror"></span>
  </div>
  <div class="row">
    <label for="pwd-input">密码:</label>
    <input id="pwd-input" type="password" aria-label="密码框" value="P@ssw0rd" />
  </div>
  <div class="row">
    <input id="chk-option" type="checkbox" aria-label="启用选项" />
    <label for="chk-option">启用选项</label>
    <select id="cmb-options" aria-label="下拉框">
      <option value="A">选项A</option>
      <option value="B">选项B</option>
      <option value="C">选项C</option>
    </select>
  </div>
  <div id="nav-bar" class="row">
    <button id="btn-nav-sub" type="button" aria-label="同源导航">导航到同源子页</button>
    <button id="btn-nav-hash" type="button" aria-label="SPA导航">SPA Hash 变更</button>
    <a id="lnk-external" href="https://untrusted.example.invalid/blocked">非白名单外部跳转</a>
    <span id="nav-status">page:home</span>
  </div>
  <script>
    let clickCount = 0;
    const btnSubmit = document.getElementById('btn-submit');
    const txtCount = document.getElementById('txt-count');
    const btnDelete = document.getElementById('btn-delete');
    const txtStatus = document.getElementById('txt-action-status');
    const txtInput = document.getElementById('txt-input');
    const txtMirror = document.getElementById('txt-input-mirror');
    const navStatus = document.getElementById('nav-status');

    btnSubmit.addEventListener('click', () => {
      clickCount += 1;
      txtCount.textContent = 'count:' + clickCount;
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage('primary-invoke');
      }
    });

    btnDelete.addEventListener('click', () => {
      txtStatus.textContent = 'action:deleted';
    });

    txtInput.addEventListener('input', () => {
      txtMirror.textContent = 'mirror:' + txtInput.value;
    });

    document.getElementById('btn-nav-sub').addEventListener('click', () => {
      window.location.href = '/sub';
    });

    document.getElementById('btn-nav-hash').addEventListener('click', () => {
      history.pushState({ page: 'spa' }, '', '/spa-view');
      navStatus.textContent = 'page:spa-view';
    });
  </script>
</body>
</html>
""";

    private const string SubPageHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8" />
  <title>PhantomWin WebView2 SubPage</title>
</head>
<body>
  <h2 id="sub-heading">同源子页面</h2>
  <p id="nav-location">page:sub</p>
  <button id="btn-back" type="button" aria-label="返回主页" onclick="window.location.href='/'">返回主页</button>
</body>
</html>
""";

    private const string BlockedTargetHtml = """
<!DOCTYPE html>
<html lang="zh-CN">
<head><meta charset="utf-8" /><title>Blocked Target</title></head>
<body><p id="blocked-page">blocked</p></body>
</html>
""";
}
