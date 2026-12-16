using System;

namespace FeatBit.Sdk.Server.Utils;

internal static class UriExtensions
{
    public static Uri WithTrailingSlash(this Uri uri)
    {
        if (uri == null || !uri.IsAbsoluteUri || uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
        {
            return uri;
        }

        // A trailing slash keeps the last path segment when resolving a relative URI.
        return new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
    }
}
