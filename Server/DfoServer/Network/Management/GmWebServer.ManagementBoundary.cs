using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    // 与真实路由共用此委托；网卡快照只在装配时读取，不在请求中枚举或解析域名。
    // gmToken 为空时保持“管理路由仅接受本机来源”的原行为；配置令牌后 /gm/* 与 /api/* 允许远端凭令牌访问，
    // 本机来源仍免令牌，Host 端口、Origin 同源与 X-GM-Request 检查不变。
    internal static Func<HttpContext, RequestDelegate, Task> CreateRequestBoundary(int managementPort, bool clientPages,
        Func<IEnumerable<IPAddress>>? localAddresses = null, Action<string>? reportSnapshotFailure = null, string? gmToken = null)
    {
        var local = new HashSet<IPAddress>();
        if (managementPort != 0)
        {
            try
            {
                local = (localAddresses?.Invoke() ?? NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(network => network.GetIPProperties().UnicastAddresses).Select(item => item.Address))
                    .Select(NormalizeAddress).Where(address => (address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                        && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)).ToHashSet();
            }
            catch (Exception error) when (error is NetworkInformationException or SocketException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                (reportSnapshotFailure ?? Console.Error.WriteLine)("[WARN] [gm_local_addresses_failed] Local interface snapshot unavailable; "
                    + "only loopback and the actual local endpoint remain allowed. " + error.GetType().Name + ": " + error.Message);
            }
        }
        bool tokenGate = !string.IsNullOrEmpty(gmToken);
        return async (context, next) =>
        {
            string host = context.Request.Host.Host;
            var peer = context.Connection.RemoteIpAddress is { } remote ? NormalizeAddress(remote) : null;
            var listener = context.Connection.LocalIpAddress is { } endpoint ? NormalizeAddress(endpoint) : null;
            bool loopback = peer is not null && IPAddress.IsLoopback(peer);
            bool localhost = loopback && string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
            bool listenerHost = IPAddress.TryParse(host, out var address) && NormalizeAddress(address).Equals(listener);
            // 公网客户端的 Host 是公网 IP 或域名（NAT 部署时与网卡地址不同），令牌模式只要求 Host 端口等于真实监听端口。
            bool tokenHost = tokenGate && (context.Request.Host.Port ?? 80) == context.Connection.LocalPort;
            if (!localhost && !listenerHost && !tokenHost)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            bool recharge = context.Request.Path.StartsWithSegments(RechargeRoot.TrimEnd('/'), StringComparison.Ordinal);
            bool clientPath = clientPages && (context.Request.Path.StartsWithSegments("/client", StringComparison.Ordinal) ||
                recharge || context.Request.Path == "/favicon.ico");
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            // 登录页必须放行内联脚本（表单拦截 + fetch），其余管理页保持 default-src 'self'。
            bool loginPath = context.Request.Path == LoginRoute;
            context.Response.Headers["Content-Security-Policy"] = clientPath
                ? "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'"
                : loginPath
                ? "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'"
                : "default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            if (!clientPath)
            {
                if (managementPort == 0)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (context.Connection.LocalPort != managementPort ||
                    (context.Request.Host.Port ?? 80) != context.Connection.LocalPort)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                bool sameMachine = peer is not null && listener is not null && (loopback || peer.Equals(listener) || local.Contains(peer));
                bool tokenPath = context.Request.Path.StartsWithSegments("/gm", StringComparison.Ordinal) ||
                    context.Request.Path.StartsWithSegments("/api", StringComparison.Ordinal);
                if (!sameMachine && (!tokenGate || !tokenPath))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (!sameMachine)
                {
                    // 令牌只经 POST /gm/session 的 JSON 体换一次会话 Cookie；URL 查询串与请求头都不再承载它。
                    if (tokenGate && context.Request.Path == LoginRoute && HttpMethods.IsGet(context.Request.Method))
                    {
                        await WriteLoginPageAsync(context);
                        return;
                    }
                    if (tokenGate && context.Request.Path == SessionRoute && HttpMethods.IsPost(context.Request.Method))
                    {
                        if (!await TryIssueSessionAsync(context, gmToken!))
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    if (Authorize(context, gmToken!) == TokenGate.Denied)
                    {
                        // 浏览器打开 /gm 页时给表单页，不再是一页 403 文本；接口保持 403。
                        if (tokenGate && HttpMethods.IsGet(context.Request.Method) &&
                            context.Request.Path.StartsWithSegments("/gm", StringComparison.Ordinal))
                        {
                            context.Response.Redirect(LoginRoute, permanent: false);
                            return;
                        }
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
            }
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                // 保留充值票据和几何只读POST的原合同；管理来源不能由这些请求头替代证明。
                string? origin = context.Request.Headers.Origin;
                bool geometryQuery = clientPages && HttpMethods.IsPost(context.Request.Method) && context.Request.Path == GeometryBatchRoute;
                if ((!geometryQuery && context.Request.Headers[recharge ? "X-Recharge-Request" : "X-GM-Request"] != "1") ||
                    origin is not null && origin != "http://" + context.Request.Host.Value)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next(context);
        };
    }

    enum TokenGate { Allowed, Denied }

    // 令牌门只认会话 Cookie 或 X-GM-Token 请求头。URL 查询串会进代理与浏览器历史，不再接受。
    static TokenGate Authorize(HttpContext context, string expected) =>
        TokenMatches(expected, context.Request.Headers["X-GM-Token"].ToString()) ||
        TokenMatches(expected, context.Request.Cookies["gm_token"])
            ? TokenGate.Allowed : TokenGate.Denied;

    // 浏览器侧唯一入口：表单把令牌 POST 到 /gm/session，换取 HttpOnly 会话 Cookie 后跳回 /gm/。
    static async Task<bool> TryIssueSessionAsync(HttpContext context, string expected)
    {
        if (context.Request.ContentLength is > 4096) return false;
        string body;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8))
            body = await reader.ReadToEndAsync();
        string? presented;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            presented = document.RootElement.TryGetProperty("token", out var value) &&
                value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
        }
        catch (System.Text.Json.JsonException) { return false; }
        if (!TokenMatches(expected, presented)) return false;
        context.Response.Headers.SetCookie = SessionCookie(expected, context.Request.IsHttps);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync("{\"ok\":true}");
        return true;
    }

    // Secure 只在 HTTPS（含反代转发的 https）下加；明文 http 加 Secure 会让浏览器直接丢弃该 Cookie。
    static string SessionCookie(string token, bool secure) =>
        "gm_token=" + token + "; HttpOnly; SameSite=Strict; Path=/" + (secure ? "; Secure" : "");

    static Task WriteLoginPageAsync(HttpContext context)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsync(LoginPage);
    }

    internal const string LoginRoute = "/gm/login";
    internal const string SessionRoute = "/gm/session";

    const string LoginPage = """
        <!doctype html><meta charset="utf-8"><title>95JP GM</title>
        <body style="font:14px/1.6 system-ui;margin:4rem auto;max-width:20rem;padding:0 1rem">
        <h1 style="font-size:1.1rem">95JP GM</h1>
        <form id="f"><input id="t" type="password" placeholder="GM 令牌" autofocus
        style="width:100%;padding:.5rem;box-sizing:border-box">
        <button style="margin-top:.75rem;padding:.5rem 1rem">进入</button></form>
        <p id="e" style="color:#c00"></p>
        <script>
        document.getElementById('f').onsubmit = async event => {
          event.preventDefault();
          const response = await fetch('/gm/session', { method: 'POST',
            headers: { 'Content-Type': 'application/json', 'X-GM-Request': '1' },
            body: JSON.stringify({ token: document.getElementById('t').value }) });
          if (response.ok) location.href = '/gm/';
          else document.getElementById('e').textContent = '令牌无效';
        };
        </script>
        """;


    // 常量时间比较：先各自 SHA-256 成定长摘要，避免按字节时序泄露令牌。
    static bool TokenMatches(string expected, string? presented) =>
        !string.IsNullOrEmpty(presented) && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(presented)));

    private static IPAddress NormalizeAddress(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
