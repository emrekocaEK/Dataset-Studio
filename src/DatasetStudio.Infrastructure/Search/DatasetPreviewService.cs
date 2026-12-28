using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Dtos;
using DatasetStudio.Application.Processing;
using DatasetStudio.Domain.Entities;
using DatasetStudio.Domain.Enums;
using DatasetStudio.Domain.Rules;
using DatasetStudio.Domain.ValueObjects;
using DatasetStudio.Infrastructure.Connectors;
using DatasetStudio.Infrastructure.Parsing;
using Microsoft.Extensions.Logging;

namespace DatasetStudio.Infrastructure.Search;

public sealed class DatasetPreviewService : IDatasetPreviewService
{
    private const int PreviewByteBudget = 256 * 1024;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly HuggingFaceDatasetProvider _huggingFace;
    private readonly ICredentialStore _credentials;
    private readonly ILogger<DatasetPreviewService> _logger;

    public DatasetPreviewService(
        IHttpClientFactory httpClientFactory,
        HuggingFaceDatasetProvider huggingFace,
        ICredentialStore credentials,
        ILogger<DatasetPreviewService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _huggingFace = huggingFace;
        _credentials = credentials;
        _logger = logger;
    }

    public async Task<DatasetPreviewDto> PreviewAsync(
        DatasetCandidate candidate,
        Guid userId,
        int maxRows = 100,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(maxRows <= 0 ? 100 : maxRows, 1, 100);
        var files = candidate.GetFiles();

        // 1. Hugging Face: use datasets-server /rows ONLY for read-only preview (never saved as full dataset!)
        if (candidate.Platform == DiscoveryMethod.HuggingFace)
        {
            return await _huggingFace.FetchPreviewAsync(
                candidate.Id,
                candidate.ExternalId,
                candidate.Title,
                candidate.Description,
                files,
                candidate.EstimatedRowCount,
                clamped,
                ct);
        }

        // 2. Direct CSV / TSV / JSONL preview via HTTP Range (<= 256 KB, max 100 rows)
        var direct = files.FirstOrDefault(f => f.Format is DocumentKind.Csv or DocumentKind.Jsonl);
        if (direct is not null && Uri.TryCreate(direct.DownloadUrl, UriKind.Absolute, out var uri))
        {
            try
            {
                var client = _httpClientFactory.CreateClient(StreamingFileDownloader.HttpClientName);
                string? kaggleCred = null;
                if (uri.Host.EndsWith("kaggle.com", StringComparison.OrdinalIgnoreCase))
                    kaggleCred = await _credentials.GetKeyAsync(userId, ProviderKind.Kaggle, ct);

                var (bytes, status, err) = await ReadRangeSliceAsync(client, uri, PreviewByteBudget, kaggleCred, ct);
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new DatasetPreviewDto(
                        candidate.Id,
                        candidate.Title,
                        IsPreviewOnly: true,
                        PreviewRowCount: 0,
                        TotalEstimatedRows: candidate.EstimatedRowCount,
                        Columns: candidate.GetColumns(),
                        Rows: [],
                        Files: files,
                        ReadmeExcerpt: candidate.Description,
                        RequiresAuth: true,
                        MissingProvider: uri.Host.EndsWith("kaggle.com", StringComparison.OrdinalIgnoreCase) ? ProviderKind.Kaggle : null,
                        Message: "Bu veri setini önizlemek için platform API anahtarı gerekiyor.");
                }

                if (bytes.Length > 0 && err is null)
                {
                    var text = Encoding.UTF8.GetString(bytes);
                    if (bytes.Length == PreviewByteBudget)
                    {
                        var lastNl = text.LastIndexOf('\n');
                        if (lastNl > 0) text = text[..lastNl];
                    }

                    ParsedDocument parsed = direct.Format == DocumentKind.Csv
                        ? new CsvParser().Parse(Encoding.UTF8.GetBytes(text), uri)
                        : new JsonlParser().Parse(Encoding.UTF8.GetBytes(text), uri);

                    if (parsed.Tables.Count > 0 && parsed.Tables[0].Rows.Count > 0)
                    {
                        var tbl = parsed.Tables[0];
                        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var colIds = tbl.Headers.Select((h, i) =>
                            ColumnNameSanitizer.ToIdentifier(string.IsNullOrWhiteSpace(h) ? $"col_{i + 1}" : h, usedNames)).ToList();

                        var sampleRows = tbl.Rows.Take(clamped).ToList();
                        var cols = new List<ColumnDefinition>(colIds.Count);
                        for (var c = 0; c < colIds.Count; c++)
                        {
                            cols.Add(new ColumnDefinition
                            {
                                Name = colIds[c],
                                DisplayName = ColumnNameSanitizer.ToDisplayName(tbl.Headers[c], colIds[c]),
                                DataType = ColumnTypeInferrer.InferType(sampleRows.Take(50).Select(r => c < r.Count ? r[c] : null))
                            });
                        }

                        var rowDicts = sampleRows.Select(r =>
                        {
                            var d = new Dictionary<string, string?>(StringComparer.Ordinal);
                            for (var c = 0; c < colIds.Count; c++)
                                d[colIds[c]] = c < r.Count ? r[c] : null;
                            return d;
                        }).ToList();

                        return new DatasetPreviewDto(
                            candidate.Id,
                            candidate.Title,
                            IsPreviewOnly: true,
                            PreviewRowCount: rowDicts.Count,
                            TotalEstimatedRows: candidate.EstimatedRowCount,
                            Columns: cols,
                            Rows: rowDicts,
                            Files: files,
                            ReadmeExcerpt: candidate.Description);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Preview slice failed for candidate {CandidateId}.", candidate.Id);
            }
        }

        // 3. Fallback to cached sample rows inspected during discovery
        return new DatasetPreviewDto(
            candidate.Id,
            candidate.Title,
            IsPreviewOnly: true,
            PreviewRowCount: candidate.GetSampleRows().Count,
            TotalEstimatedRows: candidate.EstimatedRowCount,
            Columns: candidate.GetColumns(),
            Rows: candidate.GetSampleRows().Take(clamped).ToList(),
            Files: files,
            ReadmeExcerpt: candidate.Description,
            RequiresAuth: candidate.RequiresAuth && candidate.Platform == DiscoveryMethod.Kaggle,
            MissingProvider: candidate.RequiresAuth && candidate.Platform == DiscoveryMethod.Kaggle ? ProviderKind.Kaggle : null,
            Message: candidate.GetSampleRows().Count == 0
                ? "Bu dosya biçimi için hızlı önizleme mevcut değil; 'Tam Veri Setini İndir' veya 'Seçili Dosyaları İndir' ile orijinal dosyayı indirebilirsiniz."
                : null);
    }

    private static async Task<(byte[] Bytes, HttpStatusCode Status, string? Error)> ReadRangeSliceAsync(
        HttpClient client,
        Uri uri,
        int maxBytes,
        string? kaggleCredential,
        CancellationToken ct)
    {
        var current = uri;
        for (var hop = 0; hop < 8; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("User-Agent", "DatasetStudio/1.0");
            req.Headers.Range = new RangeHeaderValue(0, maxBytes - 1);
            if (!string.IsNullOrWhiteSpace(kaggleCredential) &&
                current.Host.EndsWith("kaggle.com", StringComparison.OrdinalIgnoreCase))
            {
                KaggleDatasetProvider.ApplyAuthHeader(req, kaggleCredential);
            }

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is Uri loc)
            {
                current = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                continue;
            }

            if (!resp.IsSuccessStatusCode)
                return ([], resp.StatusCode, $"HTTP {(int)resp.StatusCode}");

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            var remaining = maxBytes;
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, remaining)), ct);
                if (read == 0) break;
                ms.Write(buf, 0, read);
                remaining -= read;
            }
            return (ms.ToArray(), resp.StatusCode, null);
        }

        return ([], HttpStatusCode.BadGateway, "Too many redirects.");
    }
}
