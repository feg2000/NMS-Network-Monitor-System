using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using NetworkMonitor.Core;

namespace NetworkMonitor.Desktop;

/// <summary>
/// Signs in with the browser: opens the company's sign-in page and waits on this computer for the browser to come
/// back with a code. The code is useless without the verifier, which only this app and the server see.
/// </summary>
public static class BrowserSignIn
{
    public static async Task<CompanyLogin> RunAsync(CompanySignInInfo info, Func<Uri, Task> open, CancellationToken ct)
    {
        var registered = new Uri(info.RedirectUri);
        var (listeners, port) = Listen(registered.IsDefaultPort ? 0 : registered.Port);
        try
        {
            var redirect = $"http://{registered.Host}:{port}{(registered.AbsolutePath == "/" && !info.RedirectUri.EndsWith('/') ? "" : registered.AbsolutePath)}";
            var (state, nonce, verifier) = (Random(), Random(), Random());
            var separator = info.AuthorizeUrl.Contains('?') ? '&' : '?';
            await open(new(info.AuthorizeUrl + separator + string.Join('&', new Dictionary<string, string>
            {
                ["response_type"] = "code", ["client_id"] = info.ClientId, ["redirect_uri"] = redirect, ["scope"] = info.Scopes, ["state"] = state,
                ["nonce"] = nonce, ["code_challenge"] = Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), ["code_challenge_method"] = "S256",
            }.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"))));

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(TimeSpan.FromMinutes(5));
            var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (var listener in listeners) _ = Accept(listener, state, code, stop.Token);
            try { return new(await code.Task.WaitAsync(stop.Token), verifier, nonce, redirect); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ApiException("Nobody signed in within five minutes. Try again."); }
            finally { await stop.CancelAsync(); }
        }
        finally { foreach (var listener in listeners) listener.Dispose(); }
    }

    private static string Random() => Encode(RandomNumberGenerator.GetBytes(32));
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Only this computer can connect. "localhost" can mean either kind of address, so both are opened.</summary>
    private static (List<TcpListener> Listeners, int Port) Listen(int port)
    {
        var first = new TcpListener(IPAddress.Loopback, port);
        try { first.Start(); }
        catch (SocketException) { throw new ApiException($"Port {port} on this computer is in use, so the browser could not come back to the app."); }
        port = ((IPEndPoint)first.LocalEndpoint).Port;
        List<TcpListener> listeners = [first];
        try
        {
            var second = new TcpListener(IPAddress.IPv6Loopback, port);
            second.Start();
            listeners.Add(second);
        }
        catch (SocketException) { }
        return (listeners, port);
    }

    private static async Task Accept(TcpListener listener, string state, TaskCompletionSource<string> code, CancellationToken ct)
    {
        try
        {
            // Browsers sometimes open a connection without using it, so one must not block the next.
            while (true) _ = Answer(await listener.AcceptTcpClientAsync(ct), state, code, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private static async Task Answer(TcpClient client, string state, TaskCompletionSource<string> code, CancellationToken ct)
    {
        try
        {
            using var connection = client;
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var parts = (await reader.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct) ?? "").Split(' ');
            var query = parts.Length > 1 && parts[0] == "GET" && parts[1].Split('?', 2) is [_, var text] ? HttpUtility.ParseQueryString(text) : [];

            // Anything without the state of this sign-in did not come from it.
            var ours = query["state"] == state;
            var received = ours ? query["code"] : null;
            var message = received is { Length: > 0 } ? "You are signed in. You can close this page and go back to the app."
                : ours ? "The sign-in did not work. Go back to the app to see why." : "Nothing to see here.";
            var body = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Network Monitor</title><body style=\"font:16px sans-serif;margin:3em\">{message}");
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(ours ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), ct);
            await stream.WriteAsync(body, ct);
            await stream.FlushAsync(ct);
            if (received is { Length: > 0 }) code.TrySetResult(received);
            else if (ours) code.TrySetException(new ApiException($"The company sign-in answered: {query["error_description"] ?? query["error"] ?? "no reason given"}"));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or SocketException) { }
    }
}
