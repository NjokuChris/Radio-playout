namespace KrystalPlayout.Desktop;

/// <summary>
/// Standardized typed API response wrapper ensuring callers never assume HTTP 200
/// without verifying status codes, payload validity, or error messages.
/// </summary>
public sealed record ApiResult(bool Ok, int StatusCode, string Message)
{
    public bool IsUnauthorized => StatusCode == 401;
    public bool IsForbidden => StatusCode == 403;
    public bool IsConflict => StatusCode == 409;

    public static ApiResult Success(string message = "OK", int statusCode = 200)
        => new(true, statusCode, string.IsNullOrWhiteSpace(message) ? "OK" : message);

    public static ApiResult Fail(string message, int statusCode = 0)
        => new(false, statusCode, string.IsNullOrWhiteSpace(message) ? "Request failed." : message);
}

public sealed record ApiResult<T>(bool Ok, int StatusCode, T? Data, string Message)
{
    public bool IsUnauthorized => StatusCode == 401;
    public bool IsForbidden => StatusCode == 403;
    public bool IsConflict => StatusCode == 409;

    public static ApiResult<T> Success(T? data, string message = "OK", int statusCode = 200)
        => new(true, statusCode, data, string.IsNullOrWhiteSpace(message) ? "OK" : message);

    public static ApiResult<T> Fail(string message, int statusCode = 0)
        => new(false, statusCode, default, string.IsNullOrWhiteSpace(message) ? "Request failed." : message);
}
