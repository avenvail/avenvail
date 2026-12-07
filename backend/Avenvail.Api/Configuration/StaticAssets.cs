using Microsoft.AspNetCore.StaticFiles;

namespace Avenvail.Api.Configuration;

public static class StaticAssets
{
    /// <summary>Adds the PDF viewer's CMap (.bcmap) and ICC profile (.icc) files, which the default provider doesn't know.</summary>
    public static readonly FileExtensionContentTypeProvider ContentTypes = Create();

    private static FileExtensionContentTypeProvider Create()
    {
        var provider = new FileExtensionContentTypeProvider();
        provider.Mappings[".bcmap"] = "application/octet-stream";
        provider.Mappings[".icc"] = "application/vnd.iccprofile";
        return provider;
    }

    public static void PrepareResponse(StaticFileResponseContext ctx)
    {
        var headers = ctx.Context.Response.Headers;
        if (ctx.Context.Request.Path.StartsWithSegments("/_nuxt"))
        {
            // Nuxt emits content-hashed assets under /_nuxt/.
            headers.CacheControl = "public, max-age=31536000, immutable";
        }
        else if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || ctx.File.Name is "sw.js" or "manifest.webmanifest")
        {
            headers.CacheControl = "no-cache";
        }
    }
}
