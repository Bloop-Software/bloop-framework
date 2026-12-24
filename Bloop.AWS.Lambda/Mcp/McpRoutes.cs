using Bloop.AWS.Lambda.Routing;
using Bloop.WebApi;
using System.Net;

namespace Bloop.AWS.Lambda.Mcp;

public static class McpRoutes
{
    extension(RouteBuilder routes)
    {
        // The one address a Model Context Protocol server is reached at. Clients of the
        // older revisions also try GET, for a stream, and DELETE, to end a session; the
        // server has neither, and says so to a caller that open lets in.
        public RouteBuilder MapMcp<TContext>(
            string path, McpServer<TContext> server, Func<ApiRequest, Task<TContext>> open)
        {
            routes.Post(path, request => server.AnswerAsync(request, open));
            routes.GetThatWrites(path, NotOffered);
            routes.Delete(path, NotOffered);
            return routes;

            async Task<ApiResult> NotOffered(ApiRequest request)
            {
                await open(request);
                throw new WebApiException(HttpStatusCode.MethodNotAllowed, "This address takes POST only");
            }
        }
    }
}
