namespace MusicHoarder.Api.Endpoints;

internal static class EndpointResults
{
    public static IResult Unauthenticated() =>
        Results.Json(new { error = "unauthenticated" }, statusCode: StatusCodes.Status401Unauthorized);
}
