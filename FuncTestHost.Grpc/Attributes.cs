namespace FuncTestHost.Grpc
{
    /// <summary>
    /// Marks a method as a function entry point, giving it a stable name used for routing.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class FunctionNameAttribute : Attribute
    {
        public FunctionNameAttribute(string name) => Name = name;
        public string Name { get; }
    }

    public enum AuthorizationLevel
    {
        Anonymous = 0,
        Function = 1,
        Admin = 2,
    }

    /// <summary>
    /// Binds a method parameter / the function to an HTTP trigger.
    /// Usage mirrors Azure Functions: [HttpTrigger(AuthorizationLevel.Anonymous, "get", "post", Route = "hello/{name?}")]
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Method, AllowMultiple = false)]
    public sealed class HttpTriggerAttribute : Attribute
    {
        public HttpTriggerAttribute(AuthorizationLevel authLevel, params string[] methods)
        {
            AuthLevel = authLevel;
            Methods = methods ?? Array.Empty<string>();
        }

        public HttpTriggerAttribute(params string[] methods)
            : this(AuthorizationLevel.Anonymous, methods) { }

        public AuthorizationLevel AuthLevel { get; }
        public string[] Methods { get; }
        public string? Route { get; set; }
    }

    /// <summary>
    /// Lightweight stand-in for Azure Functions' HttpRequestData — the worker will populate this
    /// and pass it to your function method.
    /// </summary>
    public sealed class HttpRequestData
    {
        public string Method { get; init; } = "GET";
        public string Path { get; init; } = "/";
        public string Query { get; init; } = "";
        public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> RouteParams { get; init; } = new Dictionary<string, string>();
        public byte[] Body { get; init; } = Array.Empty<byte>();

        public string BodyAsString() => System.Text.Encoding.UTF8.GetString(Body);
    }

    /// <summary>
    /// Function return type: lets a function set status code, headers, and body.
    /// If your function returns a plain string/object, the worker will wrap it into a 200 JSON response.
    /// </summary>
    public sealed class HttpResponseData
    {
        public int StatusCode { get; set; } = 200;
        public Dictionary<string, string> Headers { get; } = new();
        public byte[] Body { get; set; } = Array.Empty<byte>();

        public static HttpResponseData Ok(string text, string contentType = "text/plain")
        {
            var r = new HttpResponseData { StatusCode = 200 };
            r.Headers["content-type"] = contentType;
            r.Body = System.Text.Encoding.UTF8.GetBytes(text);
            return r;
        }

        public static HttpResponseData Json(string json)
            => Ok(json, "application/json");
    }
}
