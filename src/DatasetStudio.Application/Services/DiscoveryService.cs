using DatasetStudio.Application.Abstractions;
using DatasetStudio.Application.Common;
using DatasetStudio.Domain.Enums;

namespace DatasetStudio.Application.Services;

public sealed class DiscoveryService : IDiscoveryService
{
    private readonly ISourceDiscoveryService _discovery;
    private readonly IProjectRepository _projects;
    private readonly ISchemaRepository _schemas;
    private readonly ICredentialStore _credentials;
    private readonly ICurrentUser _currentUser;

    public DiscoveryService(
        ISourceDiscoveryService discovery,
        IProjectRepository projects,
        ISchemaRepository schemas,
        ICredentialStore credentials,
        ICurrentUser currentUser)
    {
        _discovery = discovery;
        _projects = projects;
        _schemas = schemas;
        _credentials = credentials;
        _currentUser = currentUser;
    }

    public async Task<Result<DiscoveryResult>> SearchAsync(
        string topic,
        Guid? projectId = null,
        int maxResults = 15,
        CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<DiscoveryResult>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        if (string.IsNullOrWhiteSpace(topic))
            return Result<DiscoveryResult>.Validation(["Topic is required for discovery."]);

        IReadOnlyList<Domain.ValueObjects.ColumnDefinition>? columns = null;
        if (projectId.HasValue)
        {
            var projResult = await ServiceHelpers.RequireOwnedProjectAsync(_projects, _currentUser, projectId.Value, ct);
            if (projResult.IsFailure)
                return Result<DiscoveryResult>.Failure(projResult.ErrorCode!, projResult.ErrorMessage!);

            var schema = projResult.Value!.CurrentSchemaId.HasValue
                ? await _schemas.GetByIdAsync(projResult.Value.CurrentSchemaId.Value, ct)
                : await _schemas.GetLatestAsync(projectId.Value, ct);
            columns = schema?.GetColumns();
        }

        var clamped = Math.Clamp(maxResults, 1, 50);
        var result = await _discovery.DiscoverAsync(
            topic.Trim(),
            columns,
            clamped,
            new SearchContext(userResult.Value, projectId),
            ct);

        return Result<DiscoveryResult>.Success(result);
    }

    public async Task<Result<IReadOnlyList<ProviderCredentialStatus>>> GetSearchProviderStatusAsync(CancellationToken ct = default)
    {
        var userResult = ServiceHelpers.RequireUserId(_currentUser);
        if (userResult.IsFailure)
            return Result<IReadOnlyList<ProviderCredentialStatus>>.Failure(userResult.ErrorCode!, userResult.ErrorMessage!);

        var all = await _credentials.GetStatusAsync(userResult.Value, ct);
        return Result<IReadOnlyList<ProviderCredentialStatus>>.Success(all);
    }
}
