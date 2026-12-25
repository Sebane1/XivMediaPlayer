using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace XivMediaPlayer.Compositing.Tests
{
    /// <summary>
    /// A loopback HTTP server that mimics a CDN endpoint (e.g. an expired Discord
    /// attachment link returning 404) and records every request it receives.
    /// </summary>
    internal sealed class TestHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly object _lock = new();
        private readonly List<string> _requestedPaths = new();
        private Func<HttpListenerRequest, TestResponse>? _responder;
        private readonly CancellationTokenSource _cts = new();
        private Task? _acceptLoop;

        public TestHttpServer()
        {
            int port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _acceptLoop = Task.Run(() => AcceptLoopAsync());
        }

        public string BaseUrl { get; }

        public int RequestCount
        {
            get { lock (_lock) return _requestedPaths.Count; }
        }

        public IReadOnlyList<string> RequestedPaths
        {
            get { lock (_lock) return _requestedPaths.ToArray(); }
        }

        public void SetResponder(Func<HttpListenerRequest, TestResponse> responder)
        {
            lock (_lock) _responder = responder;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleAsync(context));
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            string path = context.Request.Url?.PathAndQuery ?? "/";
            lock (_lock) _requestedPaths.Add(path);

            Func<HttpListenerRequest, TestResponse>? responder;
            lock (_lock) responder = _responder;

            TestResponse response = responder?.Invoke(context.Request)
                ?? new TestResponse(404, "text/plain", Array.Empty<byte>());

            try
            {
                context.Response.StatusCode = response.StatusCode;
                context.Response.ContentType = response.ContentType;
                context.Response.ContentLength64 = response.Body.Length;
                await context.Response.OutputStream.WriteAsync(response.Body).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Client went away; nothing to do.
            }
            finally
            {
                try
                {
                    context.Response.Close();
                }
                catch (Exception)
                {
                    // Ignore.
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _listener.Close();
            }
            catch (Exception)
            {
                // Ignore.
            }
        }

        private static int GetFreePort()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }
    }

    internal readonly record struct TestResponse(int StatusCode, string ContentType, byte[] Body);
}