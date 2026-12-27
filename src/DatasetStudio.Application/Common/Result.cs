namespace DatasetStudio.Application.Common;

public class Result
{
    public bool IsSuccess { get; }
    public bool IsFailure => !IsSuccess;
    public string? ErrorCode { get; }
    public string? ErrorMessage { get; }
    public IReadOnlyList<string> ValidationErrors { get; }

    protected Result(bool isSuccess, string? errorCode, string? errorMessage, IReadOnlyList<string>? validationErrors = null)
    {
        IsSuccess = isSuccess;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        ValidationErrors = validationErrors ?? [];
    }

    public static Result Success() => new(true, null, null);
    public static Result Failure(string code, string message) => new(false, code, message);
    public static Result Validation(IReadOnlyList<string> errors) =>
        new(false, "ValidationError", errors.FirstOrDefault() ?? "Validation failed.", errors);
}

public sealed class Result<T> : Result
{
    public T? Value { get; }

    private Result(bool isSuccess, T? value, string? errorCode, string? errorMessage, IReadOnlyList<string>? validationErrors = null)
        : base(isSuccess, errorCode, errorMessage, validationErrors)
    {
        Value = value;
    }

    public static Result<T> Success(T value) => new(true, value, null, null);
    public static new Result<T> Failure(string code, string message) => new(false, default, code, message);
    public static new Result<T> Validation(IReadOnlyList<string> errors) =>
        new(false, default, "ValidationError", errors.FirstOrDefault() ?? "Validation failed.", errors);
}

public sealed class PagedResult<T>
{
    public IReadOnlyList<T> Items { get; init; } = [];
    public int TotalCount { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalPages => PageSize <= 0 ? 0 : (int)Math.Ceiling((double)TotalCount / PageSize);
}

public static class ErrorCodes
{
    public const string NotFound = "NotFound";
    public const string Forbidden = "Forbidden";
    public const string Conflict = "Conflict";
    public const string ValidationError = "ValidationError";
    public const string ProviderNotConfigured = "ProviderNotConfigured";
    public const string ExternalError = "ExternalError";
    public const string InvalidState = "InvalidState";
}
