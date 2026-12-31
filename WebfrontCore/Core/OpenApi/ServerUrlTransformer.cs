using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace WebfrontCore.Core.OpenApi;

/// <summary>
/// Makes the server url relative. IW4MAdmin only sees http behind a proxy that ends TLS, and browsers block
/// that on a https page
/// </summary>
internal sealed class ServerUrlTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        document.Servers = [new OpenApiServer { Url = "/" }];
        return Task.CompletedTask;
    }
}
