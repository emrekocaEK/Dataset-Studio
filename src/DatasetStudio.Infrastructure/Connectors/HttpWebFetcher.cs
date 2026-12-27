using System.Diagnostics;
using System.Net.Http.Headers;
using DatasetStudio.Application.Abstractions;

namespace DatasetStudio.Infrastructure.Connectors;

public sealed class HttpWebFetcher : IWebFetcher
{
    public const string HttpClientName = "DatasetStudio.WebFetcher";
    private const int BufferSize = 81920;

    private readonly IHttpClientFactory _httpClientFactory;

    public HttpWebFetcher(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public async Task<FetchResult> FetchAsync(Uri uri, FetchOptions? options = null, CancellationToken ct = default)
    {
        options ??= new FetchOptions();
        var sw = Stopwatch.StartNew();

        if (uri is null || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new FetchResult
            {
                Success = false,
                FinalUrl = uri?.ToString() ?? string.Empty,
                DurationMs = (int)sw.ElapsedMilliseconds,
                Error = "Only HTTP and HTTPS URLs are supported.",
                IsTransient = false
            };
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.Clear();
            request.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(options.UserAgent) ? "DatasetStudio/1.0" : options.UserAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html", 1.0));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xhtml+xml", 0.9));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json", 0.9));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv", 0.9));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.5));

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? uri.AbsoluteUri;
            var statusCode = (int)response.StatusCode;
            var contentType = response.Content.Headers.ContentType?.MediaType;

            if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value > options.MaxBytes)
            {
                return new FetchResult
                {
                    Success = false,
                    StatusCode = statusCode,
                    ContentType = contentType,
                    FinalUrl = finalUrl,
                    DurationMs = (int)sw.ElapsedMilliseconds,
                    Error = $"Response size exceeds maximum allowed limit of {options.MaxBytes} bytes.",
                    IsTransient = false
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                return new FetchResult
                {
                    Success = false,
                    StatusCode = statusCode,
                    ContentType = contentType,
                    FinalUrl = finalUrl,
                    DurationMs = (int)sw.ElapsedMilliseconds,
                    Error = $"HTTP {statusCode} {response.ReasonPhrase}".Trim(),
                    IsTransient = statusCode == 429 || statusCode >= 500
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
            using var ms = new MemoryStream();
            var buffer = new byte[BufferSize];
            long totalRead = 0;

            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token);
                if (read == 0)
                    break;

                totalRead += read;
                if (totalRead > options.MaxBytes)
                {
                    return new FetchResult
                    {
                        Success = false,
                        StatusCode = statusCode,
                        ContentType = contentType,
                        FinalUrl = finalUrl,
                        DurationMs = (int)sw.ElapsedMilliseconds,
                        Error = $"Response body exceeded maximum allowed limit of {options.MaxBytes} bytes.",
                        IsTransient = false
                    };
                }

                ms.Write(buffer, 0, read);
            }

            return new FetchResult
            {
                Success = true,
                StatusCode = statusCode,
                ContentType = contentType,
                Content = ms.ToArray(),
                FinalUrl = finalUrl,
                DurationMs = (int)sw.ElapsedMilliseconds,
                IsTransient = false
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new FetchResult
            {
                Success = false,
                FinalUrl = uri.AbsoluteUri,
                DurationMs = (int)sw.ElapsedMilliseconds,
                Error = $"Request timed out after {options.TimeoutSeconds}s.",
                IsTransient = true
            };
        }
        catch (HttpRequestException ex)
        {
            return new FetchResult
            {
                Success = false,
                StatusCode = ex.StatusCode.HasValue ? (int)ex.StatusCode.Value : null,
                FinalUrl = uri.AbsoluteUri,
                DurationMs = (int)sw.ElapsedMilliseconds,
                Error = ex.Message,
                IsTransient = true
            };
        }
        catch (IOException ex)
        {
            return new FetchResult
            {
                Success = false,
                FinalUrl = uri.AbsoluteUri,
                DurationMs = (int)sw.ElapsedMilliseconds,
                Error = ex.Message,
                IsTransient = true
            };
        }
    }
}
