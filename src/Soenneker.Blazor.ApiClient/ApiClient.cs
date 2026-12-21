using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Soenneker.Blazor.ApiClient.Abstract;
using Soenneker.Blazor.ApiClient.Dtos;
using Soenneker.Blazor.LogJson.Abstract;
using Soenneker.Blazor.Utils.Session.Abstract;
using Soenneker.Dtos.HttpClientOptions;
using Soenneker.Extensions.Object;
using Soenneker.Extensions.String;
using Soenneker.Utils.HttpClientCache.Abstract;
using Soenneker.Utils.Json;
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Blazor.ApiClient;

public sealed class ApiClient : IApiClient
{


    private readonly Func<object, byte[]> _serialize;

    private readonly ILogJsonInterop _logJsonInterop;
    private readonly IHttpClientCache _httpClientCache;
    private readonly ISessionUtil _sessionUtil;

    private string? _baseAddressTrimmed;
    private Uri _baseUri = null!;
    private string _anonymousCacheKey = null!;
    private string _authenticatedCacheKey = null!;
    private bool _requestResponseLogging;

    // Header cache only. Token retrieval is still delegated to SessionUtil.
    private AuthenticationHeaderValue? _cachedAuthHeader;

    private const string _authScheme = "Bearer";

    private static readonly MediaTypeHeaderValue _octetStreamMediaType = new("application/octet-stream");

    private const string _anonymous = $"{nameof(ApiClient)}-anonymous";
    private const string _authenticated = $"{nameof(ApiClient)}-authenticated";

    [RequiresUnreferencedCode("The legacy serializer uses reflection. Supply a generated JsonSerializerContext instead.")]
    [RequiresDynamicCode("The legacy serializer may require runtime code generation. Supply a generated JsonSerializerContext instead.")]
    public ApiClient(ISessionUtil sessionUtil, ILogJsonInterop logJsonInterop, IHttpClientCache httpClientCache)
    {
        _serialize = static value => JsonUtil.SerializeToUtf8Bytes(value);
        _sessionUtil = sessionUtil;
        _logJsonInterop = logJsonInterop;
        _httpClientCache = httpClientCache;
    }

    public ApiClient(ISessionUtil sessionUtil, ILogJsonInterop logJsonInterop, IHttpClientCache httpClientCache, JsonSerializerContext jsonContext)
    {
        ArgumentNullException.ThrowIfNull(jsonContext);
        _serialize = value => JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), jsonContext);
        _sessionUtil = sessionUtil;
        _logJsonInterop = logJsonInterop;
        _httpClientCache = httpClientCache;
    }

    public void Initialize(string baseAddress, bool requestResponseLogging)
    {
        if (!baseAddress.HasContent())
            throw new InvalidOperationException("BaseAddress must be set");

        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out Uri? baseUri))
            throw new InvalidOperationException("BaseAddress must be an absolute URI");

        bool isHttps = string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        bool isLoopbackHttp = baseUri.IsLoopback && string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !isLoopbackHttp)
            throw new InvalidOperationException("BaseAddress must use HTTPS unless it is a loopback HTTP URI");

        _baseAddressTrimmed = baseAddress.TrimEnd('/');
        _baseUri = baseUri;
        _anonymousCacheKey = string.Concat(_anonymous, ":", baseUri.AbsoluteUri);
        _authenticatedCacheKey = string.Concat(_authenticated, ":", baseUri.AbsoluteUri);
        _requestResponseLogging = requestResponseLogging;
    }

    public ValueTask<HttpClient> GetClient(bool? allowAnonymous = false, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();

        string cacheKey = allowAnonymous.GetValueOrDefault() ? _anonymousCacheKey : _authenticatedCacheKey;

        return _httpClientCache.Get(cacheKey, _baseUri, static baseUri =>
        {
            return new HttpClientOptions
            {
                BaseAddress = baseUri
            };
        }, cancellationToken);
    }

    public ValueTask<string> GetAccessToken(CancellationToken cancellationToken = default) =>
        _sessionUtil.GetAccessToken(cancellationToken);

    public ValueTask<HttpResponseMessage> Post(string uri, object? obj, bool logResponse = true,
        bool? allowAnonymous = false, CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Post, uri, obj, allowAnonymous.GetValueOrDefault(), logRequest: true, logResponse,
            cancellationToken);
    }

    public ValueTask<HttpResponseMessage> Post(RequestOptions options, CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Post, options.Uri, options.Object, options.AllowAnonymous.GetValueOrDefault(),
            options.LogRequest.GetValueOrDefault(), options.LogResponse.GetValueOrDefault(), cancellationToken);
    }

    public ValueTask<HttpResponseMessage> Get(string uri, bool? allowAnonymous = false,
        CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Get, uri, body: null, allowAnonymous.GetValueOrDefault(), logRequest: true,
            logResponse: true, cancellationToken);
    }

    public ValueTask<HttpResponseMessage> Get(RequestOptions options, CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Get, options.Uri, body: null, options.AllowAnonymous.GetValueOrDefault(),
            options.LogRequest.GetValueOrDefault(), options.LogResponse.GetValueOrDefault(), cancellationToken);
    }

    public ValueTask<HttpResponseMessage> Put(string uri, object obj, bool? allowAnonymous = false,
        CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Put, uri, obj, allowAnonymous.GetValueOrDefault(), logRequest: true,
            logResponse: true, cancellationToken);
    }

    public ValueTask<HttpResponseMessage> Put(RequestOptions options, CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Put, options.Uri, options.Object, options.AllowAnonymous.GetValueOrDefault(),
            options.LogRequest.GetValueOrDefault(), options.LogResponse.GetValueOrDefault(), cancellationToken);
    }

    public ValueTask<HttpResponseMessage> Delete(string uri, CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Delete, uri, body: null, allowAnonymous: false, logRequest: true, logResponse: true,
            cancellationToken);
    }

    public ValueTask<HttpResponseMessage> Delete(RequestOptions options, CancellationToken cancellationToken = default)
    {
        return SendCore(HttpMethod.Delete, options.Uri, body: null, options.AllowAnonymous.GetValueOrDefault(),
            options.LogRequest.GetValueOrDefault(), options.LogResponse.GetValueOrDefault(), cancellationToken);
    }

    public async ValueTask<HttpResponseMessage> Upload(RequestUploadOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        Uri? absoluteUri = ValidateRequestUri(options.Uri, allowAnonymous: false);

        HttpClient client = await GetClient(allowAnonymous: false, cancellationToken).ConfigureAwait(false);

        using var content = new MultipartFormDataContent();

        var fileContent = new StreamContent(options.Stream);
        fileContent.Headers.ContentType = _octetStreamMediaType;

        content.Add(fileContent, "file", options.FileName);

        if (options.Object is not null)
        {
            ByteArrayContent jsonContent = CreateJsonContent(options.Object);
            content.Add(jsonContent, "json");
        }

        bool effectiveLogRequest = _requestResponseLogging && options.LogRequest.GetValueOrDefault();

        if (effectiveLogRequest)
        {
            string requestUri = BuildRequestUri(options.Uri);
            await _logJsonInterop.LogRequest(requestUri, null, HttpMethod.Post, cancellationToken)
                                 .ConfigureAwait(false);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, absoluteUri ?? new Uri(options.Uri, UriKind.RelativeOrAbsolute));
        request.Content = content;

        request.Headers.Authorization = await GetAuthHeader(cancellationToken).ConfigureAwait(false);

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                           .ConfigureAwait(false);
    }

    private async ValueTask<HttpResponseMessage> SendCore(HttpMethod method, string uri, object? body,
        bool allowAnonymous, bool logRequest, bool logResponse, CancellationToken cancellationToken)
    {
        Uri? absoluteUri = ValidateRequestUri(uri, allowAnonymous);

        HttpClient client = await GetClient(allowAnonymous, cancellationToken).ConfigureAwait(false);

        using HttpContent? content = body is null ? null : CreateJsonContent(body);

        bool effectiveLogRequest = _requestResponseLogging && logRequest;
        bool effectiveLogResponse = _requestResponseLogging && logResponse;

        if (effectiveLogRequest)
        {
            string requestUri = BuildRequestUri(uri);
            await _logJsonInterop.LogRequest(requestUri, content, method, cancellationToken).ConfigureAwait(false);
        }

        HttpCompletionOption completion = effectiveLogResponse
            ? HttpCompletionOption.ResponseContentRead
            : HttpCompletionOption.ResponseHeadersRead;

        using var request = new HttpRequestMessage(method, absoluteUri ?? new Uri(uri, UriKind.RelativeOrAbsolute));

        if (content is not null)
            request.Content = content;

        if (!allowAnonymous)
            request.Headers.Authorization = await GetAuthHeader(cancellationToken).ConfigureAwait(false);

        HttpResponseMessage response =
            await client.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);

        if (effectiveLogResponse)
            await _logJsonInterop.LogResponse(response, cancellationToken).ConfigureAwait(false);

        return response;
    }

    private async ValueTask<AuthenticationHeaderValue> GetAuthHeader(CancellationToken cancellationToken)
    {
        string accessToken = await _sessionUtil.GetAccessToken(cancellationToken).ConfigureAwait(false);

        AuthenticationHeaderValue? cached = _cachedAuthHeader;

        if (cached is not null && string.Equals(cached.Parameter, accessToken, StringComparison.Ordinal))
        {
            return cached;
        }

        var header = new AuthenticationHeaderValue(_authScheme, accessToken);

        _cachedAuthHeader = header;

        return header;
    }

    private ByteArrayContent CreateJsonContent(object body)
    {
        var content = new ByteArrayContent(_serialize(body));
        content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=utf-8");
        return content;
    }

    private string BuildRequestUri(string uri)
    {
        if (_baseAddressTrimmed is null || uri.IsNullOrEmpty())
            return uri;

        if (uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }

        return uri[0] == '/' ? string.Concat(_baseAddressTrimmed, uri) : string.Concat(_baseAddressTrimmed, "/", uri);
    }

    private Uri? ValidateRequestUri(string uri, bool allowAnonymous)
    {
        EnsureInitialized();
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);

        if (allowAnonymous || !Uri.TryCreate(uri, UriKind.Absolute, out Uri? target))
            return null;

        if (!string.Equals(target.Scheme, _baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(target.Host, _baseUri.Host, StringComparison.OrdinalIgnoreCase) ||
            target.Port != _baseUri.Port)
        {
            throw new InvalidOperationException("Authenticated requests cannot target a different origin than BaseAddress.");
        }

        return target;
    }

    private void EnsureInitialized()
    {
        if (_baseAddressTrimmed is null)
            throw new InvalidOperationException("Initialize must be called before using the API client.");
    }
}
