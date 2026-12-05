using System.Text.Json;
using System.Text.Json.Serialization;

namespace S3Sharp.Hosting.Console;

/// <summary>
/// The one JSON dialect the console API speaks: web defaults (camelCase
/// properties, case-insensitive reads), enums as camelCase strings, and absent
/// properties instead of <c>null</c> ones.
/// </summary>
internal static class ConsoleJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>Writes a payload under <paramref name="statusCode"/> as <c>application/json</c>.</summary>
    public static Task WriteAsync<T>(HttpContext context, int statusCode, T payload)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(payload, Options, context.RequestAborted);
    }

    /// <summary>Writes a failure, deriving the status code from its stable <see cref="ConsoleApiError.Code"/>.</summary>
    public static Task WriteErrorAsync(HttpContext context, ConsoleApiError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return WriteAsync(context, ConsoleErrorCodes.StatusOf(error.Code), error);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}

/// <summary>
/// Body of every console API failure. <see cref="Code"/> is stable enough for a
/// client to branch on; <see cref="Message"/> is for humans and may change.
/// </summary>
internal sealed record ConsoleApiError(string Code, string Message);

/// <summary>Stable console error codes and the HTTP status each one maps to.</summary>
internal static class ConsoleErrorCodes
{
    public const string BadRequest = "bad_request";
    public const string InvalidJson = "invalid_json";
    public const string InvalidCredentials = "invalid_credentials";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string CsrfTokenMissing = "csrf_token_missing";
    public const string NotFound = "not_found";
    public const string MethodNotAllowed = "method_not_allowed";
    public const string Conflict = "conflict";
    public const string UnsupportedMediaType = "unsupported_media_type";
    public const string TooManyRequests = "too_many_requests";
    public const string InternalError = "internal_error";
    public const string ConsoleNotConfigured = "console_not_configured";
    public const string NotImplemented = "not_implemented";
    public const string InvalidBucketName = "invalid_bucket_name";
    public const string BucketAlreadyExists = "bucket_already_exists";
    public const string BucketNotEmpty = "bucket_not_empty";
    public const string NoSuchBucket = "no_such_bucket";
    public const string NoSuchKey = "no_such_key";
    public const string NoSuchBucketPolicy = "no_such_bucket_policy";
    public const string NoSuchAccessKey = "no_such_access_key";
    public const string NoSuchUpload = "no_such_upload";
    public const string RootKeyImmutable = "root_key_immutable";
    public const string NoSigningKey = "no_signing_key";
    public const string MalformedPolicy = "malformed_policy";

    public static int StatusOf(string code) => code switch
    {
        BadRequest or InvalidJson or InvalidBucketName or MalformedPolicy => StatusCodes.Status400BadRequest,
        InvalidCredentials or Unauthorized => StatusCodes.Status401Unauthorized,
        Forbidden or CsrfTokenMissing => StatusCodes.Status403Forbidden,
        NotFound or NoSuchBucket or NoSuchKey or NoSuchBucketPolicy or NoSuchAccessKey or NoSuchUpload
            => StatusCodes.Status404NotFound,
        MethodNotAllowed => StatusCodes.Status405MethodNotAllowed,
        Conflict or BucketAlreadyExists or BucketNotEmpty or RootKeyImmutable or NoSigningKey
            => StatusCodes.Status409Conflict,
        UnsupportedMediaType => StatusCodes.Status415UnsupportedMediaType,
        TooManyRequests => StatusCodes.Status429TooManyRequests,
        ConsoleNotConfigured => StatusCodes.Status503ServiceUnavailable,
        NotImplemented => StatusCodes.Status501NotImplemented,
        _ => StatusCodes.Status500InternalServerError,
    };
}
