using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Web;

namespace PCLCS.Auth;

public sealed class MicrosoftOAuthTokenException : IOException
{
    public string ErrorCode { get; }

    internal MicrosoftOAuthTokenException(int status, string errorCode)
        : base($"Microsoft OAuth token request failed (HTTP {status}, {errorCode}).")
    {
        ErrorCode = errorCode;
    }
}

public sealed class MicrosoftBrowserLogin : IDisposable
{
    private const string Authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0/";
    private const string Scope = "XboxLive.signin offline_access";
    public const string AxolotlClientId = "c7104738-eff0-4fc9-a4ad-59e2c72ec691";
    private static readonly Guid AxolotlClientGuid = new(AxolotlClientId);
    private static readonly Uri AxolotlRedirect = new("http://127.0.0.1:53682/oauth/microsoft/callback");
    private static readonly HttpClient TokenClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(25),
        MaxResponseContentBufferSize = 64 * 1024
    };

    private readonly TcpListener _listener;
    private readonly string _clientId;
    private readonly string _state = RandomToken();
    private readonly string _verifier = RandomToken();
    private readonly Uri _redirect;
    private bool _used;

    public Uri AuthorizationUri { get; }

    public MicrosoftBrowserLogin(string clientId)
    {
        if (!Guid.TryParseExact(clientId, "D", out var id) || id == Guid.Empty)
            throw new ArgumentException("Invalid Microsoft application client ID.", nameof(clientId));
        _clientId = clientId;
        using var sha = SHA256.Create();
        var challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(_verifier)));
        var fixedRedirect = id == AxolotlClientGuid ? AxolotlRedirect : null;
        _listener = new TcpListener(IPAddress.Loopback, fixedRedirect?.Port ?? 0) { ExclusiveAddressUse = true };
        try { _listener.Start(8); }
        catch (SocketException ex) when (fixedRedirect != null &&
            ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            throw new IOException($"无法监听微软登录回调端口 {fixedRedirect.Port}。请结束占用该端口的登录流程后重试。" +
                $" / Microsoft sign-in could not listen on port {fixedRedirect.Port}. End the sign-in using that port and try again.", ex);
        }
        _redirect = fixedRedirect ?? new Uri($"http://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        AuthorizationUri = new Uri(Authority + "authorize?" + Form(
            ("client_id", _clientId), ("response_type", "code"), ("response_mode", "query"),
            ("redirect_uri", _redirect.AbsoluteUri), ("scope", Scope), ("state", _state),
            ("code_challenge", challenge), ("code_challenge_method", "S256"), ("prompt", "select_account")));
    }

    public (string AccessToken, string RefreshToken) SignIn(Func<bool> cancelled, bool chinese)
    {
        if (cancelled()) throw new OperationCanceledException();
        using var browser = Process.Start(new ProcessStartInfo(AuthorizationUri.AbsoluteUri) { UseShellExecute = true });
        return Complete(cancelled, chinese);
    }

    internal (string AccessToken, string RefreshToken) Complete(Func<bool> cancelled, bool chinese)
    {
        var code = WaitForCode(cancelled, chinese);
        return Exchange(cancelled, "",
            ("client_id", _clientId), ("grant_type", "authorization_code"), ("code", code),
            ("redirect_uri", _redirect.AbsoluteUri), ("code_verifier", _verifier), ("scope", Scope));
    }

    public static (string AccessToken, string RefreshToken) Refresh(string clientId, string refreshToken, Func<bool> cancelled) =>
        Exchange(cancelled, refreshToken,
            ("client_id", clientId), ("grant_type", "refresh_token"), ("refresh_token", refreshToken), ("scope", Scope));

    internal string WaitForCode(Func<bool> cancelled, bool chinese)
    {
        if (_used) throw new InvalidOperationException("This login attempt has already been used.");
        _used = true;
        try
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromMinutes(5))
            {
                if (cancelled()) throw new OperationCanceledException();
                if (!_listener.Pending())
                {
                    Thread.Sleep(50);
                    continue;
                }

                using var client = _listener.AcceptTcpClient();
                using var stream = client.GetStream();
                stream.ReadTimeout = 300;
                stream.WriteTimeout = 300;
                var callback = ReadCallback(stream, _redirect);
                if (callback == null || callback.GetValues("state") is not { Length: 1 } states || states[0] != _state)
                {
                    Reply(stream, "400 Bad Request", "This request does not match the current PCL sign-in.");
                    continue;
                }

                var errors = callback.GetValues("error");
                var codes = callback.GetValues("code");
                if (errors is { Length: 1 } && codes == null)
                {
                    Reply(stream, "200 OK", chinese ? "微软授权未完成，请返回 PCL。" : "Microsoft authorization did not complete. Return to PCL.");
                    if (errors[0] == "access_denied") throw new OperationCanceledException();
                    throw new InvalidOperationException(chinese ? "微软授权未完成。请查看浏览器提示。" : "Microsoft authorization did not complete. Check the browser message.");
                }

                if (errors != null || codes is not { Length: 1 } || string.IsNullOrWhiteSpace(codes[0]))
                {
                    Reply(stream, "400 Bad Request", "The Microsoft authorization code is missing.");
                    continue;
                }
                if (cancelled()) throw new OperationCanceledException();
                Reply(stream, "200 OK", chinese ? "已收到微软授权，请返回 PCL 完成登录。" : "Microsoft authorization received. Return to PCL to finish signing in.");
                return codes[0];
            }
            throw new TimeoutException(chinese
                ? $"等待微软浏览器登录超时。请查看浏览器提示，并确认应用支持回调地址 {_redirect}。"
                : $"Timed out waiting for Microsoft sign-in. Check the browser and whether the app supports the redirect URI {_redirect}.");
        }
        finally { _listener.Stop(); }
    }

    private static System.Collections.Specialized.NameValueCollection? ReadCallback(NetworkStream stream, Uri redirect)
    {
        var buffer = new byte[8192];
        int length = 0;
        var timer = Stopwatch.StartNew();
        try
        {
            while (length < buffer.Length && timer.Elapsed < TimeSpan.FromSeconds(2))
            {
                var count = stream.Read(buffer, length, buffer.Length - length);
                if (count == 0) return null;
                var begin = Math.Max(0, length - 3);
                length += count;
                for (int i = begin; i <= length - 4; i++)
                {
                    if (buffer[i] != 13 || buffer[i + 1] != 10 || buffer[i + 2] != 13 || buffer[i + 3] != 10) continue;
                    var headers = Encoding.ASCII.GetString(buffer, 0, i).Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var request = headers[0].Split(' ');
                    if (request.Length != 3 || request[0] != "GET" ||
                        !headers.Skip(1).Any(line => string.Equals(line.Trim(), "Host: " + redirect.Authority, StringComparison.OrdinalIgnoreCase)))
                        return null;
                    var queryStart = request[1].IndexOf('?');
                    if (queryStart < 0 || request[1].Substring(0, queryStart) != redirect.AbsolutePath) return null;
                    return HttpUtility.ParseQueryString(request[1].Substring(queryStart + 1));
                }
            }
        }
        catch (IOException) { }
        return null;
    }

    private static void Reply(NetworkStream stream, string status, string message)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
        try
        {
            stream.Write(header, 0, header.Length);
            stream.Write(body, 0, body.Length);
        }
        catch (IOException) { }
    }

    private static (string AccessToken, string RefreshToken) Exchange(Func<bool> cancelled, string currentRefresh,
        params (string Name, string Value)[] fields)
    {
        if (cancelled()) throw new OperationCanceledException();
        using var cancel = new CancellationTokenSource();
        using var body = new FormUrlEncodedContent(fields.Select(field => new KeyValuePair<string, string>(field.Name, field.Value)));
        var pending = TokenClient.PostAsync(Authority + "token", body, cancel.Token);
        HttpResponseMessage received;
        try
        {
            while (!pending.IsCompleted)
            {
                if (cancelled()) cancel.Cancel();
                Thread.Sleep(50);
            }
            received = pending.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!cancelled())
        {
            throw new TimeoutException("The Microsoft token request timed out.");
        }
        finally { if (!pending.IsCompleted) cancel.Cancel(); }
        using var response = received;
        if (cancelled()) throw new OperationCanceledException();
        var data = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        JObject? json = null;
        try { json = JObject.Parse(data); }
        catch (JsonException) { }
        if (!response.IsSuccessStatusCode)
        {
            var code = json?.Value<string>("error");
            throw new MicrosoftOAuthTokenException((int)response.StatusCode,
                code is "invalid_grant" or "interaction_required" or "invalid_client" or "unauthorized_client" or "invalid_request" ? code : "unknown_error");
        }
        var access = json?.Value<string>("access_token");
        var refresh = json?.Value<string>("refresh_token") ?? currentRefresh;
        if (string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(refresh))
            throw new InvalidDataException("Microsoft did not return the required sign-in tokens.");
        return (access!, refresh);
    }

    private static string Form(params (string Name, string Value)[] fields) =>
        string.Join("&", fields.Select(field => field.Name + "=" + Uri.EscapeDataString(field.Value)));

    private static string RandomToken()
    {
        var bytes = new byte[32];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return Base64Url(bytes);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _listener.Stop();
}
