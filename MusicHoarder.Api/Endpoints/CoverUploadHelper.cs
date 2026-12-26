using Microsoft.AspNetCore.Http.Features;
using MusicHoarder.Api.Artwork;

namespace MusicHoarder.Api.Endpoints;

/// <summary>
/// Helpers shared by <see cref="SongsEndpoints"/>, <see cref="AlbumsEndpoints"/>, and
/// <see cref="PlaylistsEndpoints"/> so multipart cover upload parsing, 10 MB size-cap enforcement,
/// and image MIME sniffing stay consistent across all cover upload routes.
/// </summary>
internal static class CoverUploadHelper
{
    internal const int MaxCoverUploadBytes = 10 * 1024 * 1024;
    private const int MultipartOverheadBytes = 1024 * 64;
    private const int StreamBufferSize = 81920;

    internal sealed record ValidatedCoverImage(byte[] Bytes, string ContentType);

    internal static async Task<(IFormCollection? Form, IResult? Error)> ReadMultipartFormAsync(
        HttpRequest httpRequest,
        CancellationToken ct)
    {
        if (httpRequest.ContentLength is > MaxCoverUploadBytes + MultipartOverheadBytes)
        {
            return (null, Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        var bodySizeFeature = httpRequest.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
            bodySizeFeature.MaxRequestBodySize = MaxCoverUploadBytes + MultipartOverheadBytes;

        if (!httpRequest.HasFormContentType)
            return (null, Results.BadRequest(new { message = "Expected multipart/form-data upload." }));

        try
        {
            if (httpRequest.HttpContext.Features.Get<IFormFeature>()?.Form is null)
            {
                httpRequest.HttpContext.Features.Set<IFormFeature>(new FormFeature(httpRequest, new FormOptions
                {
                    MultipartBodyLengthLimit = MaxCoverUploadBytes + MultipartOverheadBytes,
                }));
            }

            var form = await httpRequest.ReadFormAsync(ct);
            return (form, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return (null, Results.Json(
                new { message = "Cover image is too large or malformed." },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }
    }

    internal static async Task<(ValidatedCoverImage? Image, IResult? Error)> ReadAndValidateImageAsync(
        IFormCollection form,
        CancellationToken ct)
    {
        var file = form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);
        if (file is null || file.Length == 0)
            return (null, Results.BadRequest(new { message = "Cover image file is required." }));

        if (file.Length > MaxCoverUploadBytes)
        {
            return (null, Results.Json(
                new { message = "Cover image must be 10 MB or smaller." },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        byte[] bytes;
        await using (var stream = file.OpenReadStream())
        using (var ms = new MemoryStream((int)Math.Min(file.Length, MaxCoverUploadBytes)))
        {
            var buffer = new byte[StreamBufferSize];
            int totalRead = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                totalRead += read;
                if (totalRead > MaxCoverUploadBytes)
                {
                    return (null, Results.Json(
                        new { message = "Cover image must be 10 MB or smaller." },
                        statusCode: StatusCodes.Status413PayloadTooLarge));
                }
                ms.Write(buffer, 0, read);
            }
            bytes = ms.ToArray();
        }

        if (bytes.Length == 0)
            return (null, Results.BadRequest(new { message = "Cover image file is empty." }));

        var contentType = CoverArtResolver.SniffImageMime(bytes);
        if (contentType is null)
        {
            return (null, Results.BadRequest(new
            {
                message = "Unsupported image format. Upload a JPEG, PNG, WebP, GIF, or BMP image.",
            }));
        }

        return (new ValidatedCoverImage(bytes, contentType), null);
    }
}
