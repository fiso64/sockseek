using Sockseek.Api;
using Sockseek.Server.Authentication;

namespace Sockseek.Server.Planning;

internal static class InputArtifactEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/input-artifacts", UploadAsync)
            .WithName("uploadInputArtifact")
            // Lists are checked for paths in the request that holds them; an uploaded one would not be.
            .ForKeys(ApiKeyScope.Full)
            .MapErrors(Failure)
            .WithTags("Input Artifacts")
            .WithSummary("Streams an immutable browser input into daemon-owned expiring storage.")
            .WithDescription("The browser filename is retained only as safe presentation metadata and is never used as a daemon path. No internal file-size cap is imposed.")
            .Accepts<byte[]>("application/octet-stream", "text/csv", "text/plain")
            .Produces<InputArtifactDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

    }

    private static async Task<IResult> UploadAsync(
        HttpRequest request,
        InputArtifactCoordinator artifacts,
        CancellationToken cancellationToken,
        string? fileName = null)
    {
        fileName ??= request.Headers["X-File-Name"].FirstOrDefault();
        InputArtifactDto artifact = await artifacts.UploadAsync(
            request.Body,
            fileName,
            cancellationToken).ConfigureAwait(false);
        return Results.Created(
            $"/api/input-artifacts/{artifact.ArtifactId}",
            artifact);
    }

    private static IResult? Failure(Exception exception)
        => exception switch
        {
            InputArtifactUnavailableException => Results.Json(
                new ApiErrorDto(exception.Message, ApiErrorCodes.ArtifactUnavailable),
                statusCode: StatusCodes.Status503ServiceUnavailable),
            ArgumentException => Results.BadRequest(new ApiErrorDto(
                ApiErrors.Text(exception),
                ApiErrorCodes.InvalidArtifactId)),
            _ => null,
        };
}
