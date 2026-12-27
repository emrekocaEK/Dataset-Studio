using DatasetStudio.Application.Abstractions;

namespace DatasetStudio.Infrastructure.Storage;

public sealed class LocalFileStorage : IFileStorage
{
    private readonly IAppPaths _paths;

    public LocalFileStorage(IAppPaths paths)
    {
        _paths = paths;
    }

    public async Task<string> SaveAsync(string category, string relativeName, Stream content, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(category))
            throw new ArgumentException("Category is required.", nameof(category));
        if (string.IsNullOrWhiteSpace(relativeName))
            throw new ArgumentException("Relative file name is required.", nameof(relativeName));

        var cleanCategory = category.Trim().ToLowerInvariant();
        if (cleanCategory.Contains('/') || cleanCategory.Contains('\\') || cleanCategory.Contains(".."))
            throw new UnauthorizedAccessException($"Invalid storage category '{category}'.");

        var cleanName = relativeName.Replace('\\', '/').TrimStart('/');
        var baseDir = ResolveCategoryRoot(cleanCategory);
        var fullPath = EnsureWithinRoot(baseDir, cleanName);

        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await content.CopyToAsync(fs, ct);

        return $"{cleanCategory}/{cleanName}";
    }

    public Stream OpenRead(string relativePath)
    {
        var fullPath = GetFullPath(relativePath);
        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public bool Exists(string relativePath)
    {
        try
        {
            return File.Exists(GetFullPath(relativePath));
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void Delete(string relativePath)
    {
        var fullPath = GetFullPath(relativePath);
        if (File.Exists(fullPath))
            File.Delete(fullPath);
    }

    public string GetFullPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("Relative path is required.", nameof(relativePath));

        var normalized = relativePath.Replace('\\', '/').Trim();
        if (Path.IsPathRooted(normalized) || normalized.StartsWith('/'))
            throw new UnauthorizedAccessException("Absolute paths are not permitted.");

        var slashIdx = normalized.IndexOf('/');
        if (slashIdx > 0)
        {
            var category = normalized[..slashIdx].ToLowerInvariant();
            var rest = normalized[(slashIdx + 1)..];
            var baseDir = ResolveCategoryRoot(category);
            return EnsureWithinRoot(baseDir, rest);
        }

        var defaultRoot = Path.Combine(_paths.DataRoot, "data");
        return EnsureWithinRoot(defaultRoot, normalized);
    }

    private string ResolveCategoryRoot(string category) => category switch
    {
        StorageCategories.Raw => _paths.RawDir,
        StorageCategories.Uploads => _paths.UploadsDir,
        StorageCategories.Exports => _paths.ExportsDir,
        StorageCategories.Versions => _paths.VersionsDir,
        _ => Path.Combine(_paths.DataRoot, "data", category)
    };

    private static string EnsureWithinRoot(string rootDir, string relativeSegment)
    {
        if (string.IsNullOrWhiteSpace(relativeSegment))
            throw new UnauthorizedAccessException("Empty relative path segment.");

        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var combined = Path.Combine(fullRoot, relativeSegment.Replace('/', Path.DirectorySeparatorChar));
        var fullPath = Path.GetFullPath(combined);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison))
            throw new UnauthorizedAccessException($"Path traversal detected for '{relativeSegment}'.");

        return fullPath;
    }
}
