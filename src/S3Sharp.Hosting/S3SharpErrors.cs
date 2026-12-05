using S3Sharp.Protocol.S3.Serialization;

namespace S3Sharp.Hosting;

/// <summary>
/// Renders an <see cref="S3Error"/> as the XML document S3 clients parse. HEAD
/// requests and <c>304 Not Modified</c> carry no body, and an error after the
/// response has started is dropped rather than throwing a second time.
/// </summary>
internal static class S3SharpErrors
{
    public static Task WriteAsync(HttpContext context, S3Error error)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(error);

        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        context.Response.StatusCode = error.StatusCode;
        context.Response.ContentType = "application/xml; charset=utf-8";

        if (error.RequestId is not null)
        {
            context.Response.Headers["x-amz-request-id"] = error.RequestId;
        }

        if (error.StatusCode == StatusCodes.Status304NotModified
            || HttpMethods.IsHead(context.Request.Method))
        {
            return Task.CompletedTask;
        }

        return context.Response.WriteAsync(S3Xml.Error(error));
    }
}
