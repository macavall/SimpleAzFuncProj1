using FuncTestHost.Grpc;

namespace FuncTestWorker.Functions;

/// <summary>
/// Sample functions demonstrating the Azure-Functions-style programming model.
/// </summary>
public class HelloFunctions
{
    // GET/POST /api/hello/{name?}
    [FunctionName("Hello")]
    public HttpResponseData Hello(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = "api/hello/{name?}")] HttpRequestData req,
        string? name)
    {
        name ??= req.Query.Contains("name=")
            ? System.Web.HttpUtility.ParseQueryString(req.Query)["name"]
            : null;

        var body = string.IsNullOrWhiteSpace(name)
            ? "Hello, world!"
            : $"Hello, {name}!";

        return HttpResponseData.Ok(body);
    }

    // POST /api/echo — echoes body as JSON
    [FunctionName("Echo")]
    public object Echo(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/echo")] HttpRequestData req)
    {
        return new
        {
            method = req.Method,
            path = req.Path,
            bodyLength = req.Body.Length,
            body = req.BodyAsString(),
        };
    }

    // GET /api/health — returns plain string (wrapped to 200 text/plain)
    [FunctionName("Health")]
    public string Health(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/health")] HttpRequestData req)
        => "OK";
}
