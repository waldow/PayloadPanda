using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using PayloadPanda.Models;

namespace PayloadPanda.Services;

public class HttpService
{
    public bool SslVerification { get; set; } = true;

    // Connections are pooled separately for each certificate policy.
    private readonly Dictionary<bool, HttpClient> _clients = [];
    private readonly object _clientsLock = new();

    private HttpClient GetClient()
    {
        var verifySsl = SslVerification;
        lock (_clientsLock)
        {
            if (_clients.TryGetValue(verifySsl, out var existing))
                return existing;

            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                // No cookie jar: a Set-Cookie from one response must not silently ride along
                // on later requests. Only a Cookie row in the Headers grid sends cookies, so
                // the request matches the cURL export and the raw-socket transport.
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            if (!verifySsl)
                handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _clients[verifySsl] = client;
            return client;
        }
    }

    public async Task<ResponseModel> SendAsync(RequestModel request, CancellationToken ct)
    {
        var composed = RequestComposer.Compose(request, includeClientDefaults: true);
        var client = GetClient();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 1, 300)));
        var token = timeoutCts.Token;

        var sw = Stopwatch.StartNew();
        using var httpResponse = await SendFollowingRedirectsAsync(client, composed, request, token).ConfigureAwait(false);
        await using var stream = await httpResponse.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var (bodyBytes, truncated) = await ResponseText
            .ReadCappedAsync(stream, ResponseText.MaxBodyBytes, token)
            .ConfigureAwait(false);
        sw.Stop();

        // NonValidated yields each header line as the server sent it, without the parsing
        // that would re-split or re-join values.
        var headers = new List<KeyValuePair<string, string>>();
        AddRawHeaders(headers, httpResponse.Headers.NonValidated);
        AddRawHeaders(headers, httpResponse.Content.Headers.NonValidated);
        var contentType = ResponseModel.FindHeader(headers, "Content-Type") ?? string.Empty;

        return new ResponseModel
        {
            StatusCode = (int)httpResponse.StatusCode,
            ReasonPhrase = httpResponse.ReasonPhrase ?? string.Empty,
            Headers = headers,
            Body = ResponseText.Decode(bodyBytes, contentType),
            BodyBytes = bodyBytes,
            Duration = sw.Elapsed,
            ContentType = contentType,
            ResponseSize = bodyBytes.Length,
            IsTruncated = truncated
        };
    }

    private static async Task<HttpResponseMessage> SendFollowingRedirectsAsync(
        HttpClient client, ComposedRequest composed, RequestModel request, CancellationToken token)
    {
        var method = ToHttpMethod(composed.Method);
        var uri = composed.Uri;
        var headers = composed.Headers.ToList();
        var dropContent = false;
        for (var redirects = 0; ; redirects++)
        {
            using var message = new HttpRequestMessage(method, uri);
            if (composed.HasBody && !dropContent)
                message.Content = new WireBodyContent(composed.Body);
            foreach (var (key, value) in headers)
            {
                if (!message.Headers.TryAddWithoutValidation(key, value) && !dropContent)
                {
                    message.Content ??= new ByteArrayContent([]);
                    message.Content.Headers.TryAddWithoutValidation(key, value);
                }
            }

            var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (!request.FollowRedirects || redirects >= 50 || status is not (300 or 301 or 302 or 303 or 307 or 308) ||
                response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next) ||
                next.Scheme is not ("https" or "http") || (uri.Scheme == "https" && next.Scheme == "http"))
                return response;

            response.Dispose();
            // Match HttpClient's credential handling on each hop. A custom credential or
            // explicit cookie is scoped to the original origin, including scheme and port.
            headers.RemoveAll(h => h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                                   h.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
            if (uri.Scheme != next.Scheme || !uri.IdnHost.Equals(next.IdnHost, StringComparison.OrdinalIgnoreCase) || uri.Port != next.Port)
            {
                headers.RemoveAll(h => RequestSecrets.IsCredentialHeader(h.Key, request) ||
                    h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase));
            }
            if ((status == 303 && method != HttpMethod.Head && method != HttpMethod.Get) ||
                (status is 300 or 301 or 302 && method == HttpMethod.Post))
            {
                method = HttpMethod.Get;
                dropContent = true;
                headers.RemoveAll(h => h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase));
            }
            uri = next;
        }
    }

    private static void AddRawHeaders(List<KeyValuePair<string, string>> target, HttpHeadersNonValidated source)
    {
        foreach (var (name, values) in source)
        {
            foreach (var value in values)
                target.Add(new(name, value));
        }
    }

    private static HttpMethod ToHttpMethod(HttpMethodType method) => method switch
    {
        HttpMethodType.GET => HttpMethod.Get,
        HttpMethodType.POST => HttpMethod.Post,
        HttpMethodType.PUT => HttpMethod.Put,
        HttpMethodType.DELETE => HttpMethod.Delete,
        HttpMethodType.PATCH => HttpMethod.Patch,
        HttpMethodType.HEAD => HttpMethod.Head,
        HttpMethodType.OPTIONS => HttpMethod.Options,
        _ => HttpMethod.Get
    };
}
