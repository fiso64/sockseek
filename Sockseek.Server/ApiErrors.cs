using System.Text.Json;
using Sockseek.Api;
using Sockseek.Core.Services;

namespace Sockseek.Server;

internal static class ApiErrors
{
    public static bool IsInvalidRequest(Exception exception)
        => exception is ArgumentException
            || exception.Message.StartsWith("Input error:", StringComparison.Ordinal);

    /// <summary>
    /// Answers whatever an endpoint throws with its feature's own error
    /// responses, so the handler itself only describes the successful path.
    /// </summary>
    /// <remarks>What the feature has no answer for (null) fails, and is logged, like any other request.</remarks>
    public static RouteHandlerBuilder MapErrors(this RouteHandlerBuilder route, Func<Exception, IResult?> failure)
        => route.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context).ConfigureAwait(false); }
            catch (Exception exception)
            {
                if (failure(exception) is not { } answer) throw;
                return answer;
            }
        });

    public static IResult BadRequest(Exception exception)
        => Results.BadRequest(new ApiErrorDto(Text(exception), exception is UnsupportedNameFormatVariableException
            ? ApiErrorCodes.InvalidNameFormatVariable : ApiErrorCodes.InvalidRequest));

    /// <summary>The message without the name of the C# parameter, which .NET appends and which means nothing to a client.</summary>
    public static string Text(Exception exception)
        => exception is ArgumentException { ParamName: { Length: > 0 } parameter }
            ? exception.Message.Replace($" (Parameter '{parameter}')", "", StringComparison.Ordinal) : exception.Message;

    /// <summary>What is wrong with a request that could not be read.</summary>
    public static string UnreadableRequest(BadHttpRequestException exception)
    {
        if (exception.InnerException is JsonException { Path: { Length: > 0 } path } json)
        {
            const string missing = "required properties including: ";
            int at = json.Message.IndexOf(missing, StringComparison.Ordinal);
            return at < 0 ? $"The request body is not valid at '{path}'."
                : $"The request body lacks {json.Message[(at + missing.Length)..].Split('.')[0]} at '{path}'.";
        }
        return exception.Message.StartsWith("Implicit body inferred", StringComparison.Ordinal)
            ? "A JSON request body is required." : exception.Message;
    }
}
