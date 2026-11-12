using CoSync.Protocol;

namespace CoSync.Server;

/// <summary>
/// HTTP side of file sync. Every request carries the user's access token as a Bearer token.
///   GET  /files/manifest?since=N  → the manifest (FileWire.EncodeManifest); header X-CoSync-Store = store id
///   POST /files/missing           → body and response: concatenated 32-byte chunk hashes; returns the ones the server lacks
///   PUT  /files/blobs/{hash}      → upload one chunk (at most FileLimits.ChunkSize); its content must hash to {hash}
///   GET  /files/blobs/{hash}      → download one chunk
/// </summary>
public static class FileEndpoints
{
    const int MaxMissingQuery = 100_000;

    public static void MapFileEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/files").AddEndpointFilter(async (context, next) =>
        {
            var auth = context.HttpContext.RequestServices.GetRequiredService<TokenAuthenticator>();
            var header = context.HttpContext.Request.Headers.Authorization.ToString();
            var name = header.StartsWith("Bearer ", StringComparison.Ordinal) ? auth.Authenticate(header[7..].Trim()) : null;
            if (name == null) return Results.Unauthorized();
            context.HttpContext.Items["user"] = name;
            return await next(context);
        });

        group.MapGet("/manifest", (HttpContext http, FileStore files, long since = 0) =>
        {
            http.Response.Headers["X-CoSync-Store"] = files.StoreId;
            return Results.Bytes(files.EncodeManifest(Math.Max(0, since)), "application/octet-stream");
        });

        group.MapPost("/missing", async (HttpContext http, FileStore files) =>
        {
            using var ms = new MemoryStream();
            await http.Request.Body.CopyToAsync(ms, http.RequestAborted);
            if (ms.Length % FileLimits.HashBytes != 0 || ms.Length / FileLimits.HashBytes > MaxMissingQuery)
                return Results.BadRequest("Body must be up to 100000 concatenated 32-byte hashes.");

            var body = ms.GetBuffer();
            var missing = new MemoryStream();
            for (int offset = 0; offset < ms.Length; offset += FileLimits.HashBytes)
            {
                var hash = body.AsSpan(offset, FileLimits.HashBytes).ToArray();
                if (!files.HasBlob(hash)) missing.Write(hash);
            }
            return Results.Bytes(missing.ToArray(), "application/octet-stream");
        });

        group.MapPut("/blobs/{hash}", async (string hash, HttpContext http, FileStore files) =>
        {
            if (!FileWire.TryParseHash(hash, out var bytes)) return Results.BadRequest("Bad hash.");
            if (http.Request.ContentLength > FileLimits.ChunkSize) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            return await files.PutBlobAsync(bytes, http.Request.Body, http.RequestAborted) switch
            {
                FileStore.PutResult.Stored => Results.NoContent(),
                FileStore.PutResult.TooLarge => Results.StatusCode(StatusCodes.Status413PayloadTooLarge),
                _ => Results.BadRequest("Content doesn't match its hash."),
            };
        });

        group.MapGet("/blobs/{hash}", (string hash, FileStore files) =>
        {
            if (!FileWire.TryParseHash(hash, out var bytes)) return Results.BadRequest("Bad hash.");
            var path = files.BlobPath(bytes);
            return File.Exists(path) ? Results.File(path, "application/octet-stream") : Results.NotFound();
        });
    }
}
