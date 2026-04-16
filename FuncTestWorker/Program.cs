using System.Reflection;
using System.Text;
using System.Text.Json;
using FuncTestHost.Grpc;
using Google.Protobuf;
using Grpc.Core;

internal class Program
{
    private static void Main(string[] args)
    {
        // --- Parse args: --host <h> --port <p> --workerId <id> ---
        string host = "127.0.0.1";
        int port = 50051;
        string workerId = Guid.NewGuid().ToString();
        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--host": host = args[++i]; break;
                case "--port": port = int.Parse(args[++i]); break;
                case "--workerId": workerId = args[++i]; break;
            }
        }

        Console.WriteLine($"[worker] starting gRPC server on {host}:{port} (workerId={workerId})");

        var registry = FunctionRegistry.Discover();
        Console.WriteLine($"[worker] discovered {registry.Functions.Count} function(s):");
        foreach (var f in registry.Functions.Values)
            Console.WriteLine($"  - {f.Name}  [{string.Join(",", f.Methods)}]  route={f.Route}");

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(new WorkerIdentity(workerId));
        builder.Services.AddSingleton(registry);
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(port, lo => lo.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2);
        });

        var app = builder.Build();
        app.MapGrpcService<WorkerServiceImpl>();
        app.MapGet("/", () => "FuncTestWorker gRPC endpoint. Use gRPC to invoke.");
        app.Run();
    }
}

public sealed record WorkerIdentity(string Id);

public sealed class FunctionDescriptor
{
    public required string Name { get; init; }
    public required string Route { get; init; }           // no leading slash
    public required string[] Methods { get; init; }        // upper-case
    public required AuthorizationLevel AuthLevel { get; init; }
    public required MethodInfo Method { get; init; }
    public required ParameterInfo[] Parameters { get; init; }
    public object? Instance { get; init; }                 // null for static methods
}

public sealed class FunctionRegistry
{
    public Dictionary<string, FunctionDescriptor> Functions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static FunctionRegistry Discover()
    {
        var reg = new FunctionRegistry();
        var asm = typeof(Program).Assembly;

        foreach (var type in SafeGetTypes(asm))
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic
                                                 | BindingFlags.Instance | BindingFlags.Static))
            {
                var funcName = method.GetCustomAttribute<FunctionNameAttribute>();
                if (funcName is null) continue;

                var trigger = method.GetCustomAttribute<HttpTriggerAttribute>()
                              ?? method.GetParameters()
                                       .Select(p => p.GetCustomAttribute<HttpTriggerAttribute>())
                                       .FirstOrDefault(a => a is not null);
                if (trigger is null) continue;

                var route = (trigger.Route ?? funcName.Name).Trim('/');
                var methods = trigger.Methods is { Length: > 0 }
                    ? trigger.Methods.Select(m => m.ToUpperInvariant()).ToArray()
                    : new[] { "GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS" };

                object? instance = null;
                if (!method.IsStatic)
                {
                    try { instance = Activator.CreateInstance(type); }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[worker] cannot instantiate {type.FullName} for function {funcName.Name}: {ex.Message}");
                        continue;
                    }
                }

                reg.Functions[funcName.Name] = new FunctionDescriptor
                {
                    Name = funcName.Name,
                    Route = route,
                    Methods = methods,
                    AuthLevel = trigger.AuthLevel,
                    Method = method,
                    Parameters = method.GetParameters(),
                    Instance = instance,
                };
            }
        }

        return reg;
    }

    private static IEnumerable<Type> SafeGetTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null)!; }
    }
}

public class WorkerServiceImpl : Worker.WorkerBase
{
    private readonly WorkerIdentity _identity;
    private readonly FunctionRegistry _registry;
    private readonly ILogger<WorkerServiceImpl> _logger;

    public WorkerServiceImpl(WorkerIdentity identity, FunctionRegistry registry, ILogger<WorkerServiceImpl> logger)
    {
        _identity = identity;
        _registry = registry;
        _logger = logger;
    }

    public override Task<InitResponse> Init(InitRequest request, ServerCallContext context)
    {
        _logger.LogInformation("[worker] Init from host version {Version}", request.HostVersion);

        var resp = new InitResponse
        {
            WorkerId = _identity.Id,
            WorkerVersion = "functestworker-1.0",
        };
        foreach (var f in _registry.Functions.Values)
        {
            var m = new FunctionMetadata
            {
                Name = f.Name,
                Route = f.Route,
                AuthLevel = f.AuthLevel.ToString().ToLowerInvariant(),
            };
            m.Methods.AddRange(f.Methods);
            resp.Functions.Add(m);
        }
        return Task.FromResult(resp);
    }

    public override async Task<InvocationResponse> Invoke(InvocationRequest request, ServerCallContext context)
    {
        _logger.LogInformation("[worker] Invoke function={Name} {Method} {Path} (id={Id})",
            request.FunctionName, request.Method, request.Path, request.InvocationId);

        if (!_registry.Functions.TryGetValue(request.FunctionName, out var descriptor))
        {
            return ErrorResponse(request.InvocationId, 404, $"Function '{request.FunctionName}' not found.");
        }

        var reqData = new HttpRequestData
        {
            Method = request.Method,
            Path = request.Path,
            Query = request.Query,
            Headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase),
            RouteParams = new Dictionary<string, string>(request.RouteParams, StringComparer.OrdinalIgnoreCase),
            Body = request.Body.ToByteArray(),
        };

        // Build parameter values for the target method.
        var parameterValues = new object?[descriptor.Parameters.Length];
        for (int i = 0; i < descriptor.Parameters.Length; i++)
        {
            var p = descriptor.Parameters[i];
            if (p.ParameterType == typeof(HttpRequestData))
            {
                parameterValues[i] = reqData;
            }
            else if (p.ParameterType == typeof(string) && reqData.RouteParams.TryGetValue(p.Name ?? "", out var rv))
            {
                parameterValues[i] = rv;
            }
            else if (p.HasDefaultValue)
            {
                parameterValues[i] = p.DefaultValue;
            }
            else if (p.ParameterType.IsValueType)
            {
                parameterValues[i] = Activator.CreateInstance(p.ParameterType);
            }
            else
            {
                parameterValues[i] = null;
            }
        }

        object? result;
        try
        {
            result = descriptor.Method.Invoke(descriptor.Instance, parameterValues);
            if (result is Task task)
            {
                await task.ConfigureAwait(false);
                var resultProp = task.GetType().GetProperty("Result");
                result = resultProp?.GetValue(task);
                if (result?.GetType().FullName == "System.Threading.Tasks.VoidTaskResult") result = null;
            }
        }
        catch (Exception ex)
        {
            var inner = ex.InnerException ?? ex;
            _logger.LogError(inner, "[worker] function {Name} threw", descriptor.Name);
            return ErrorResponse(request.InvocationId, 500, inner.Message);
        }

        return BuildResponse(request.InvocationId, result);
    }

    private static InvocationResponse BuildResponse(string invocationId, object? result)
    {
        var resp = new InvocationResponse { InvocationId = invocationId, StatusCode = 200 };

        switch (result)
        {
            case null:
                resp.StatusCode = 204;
                return resp;

            case HttpResponseData r:
                resp.StatusCode = r.StatusCode == 0 ? 200 : r.StatusCode;
                foreach (var h in r.Headers) resp.Headers[h.Key] = h.Value;
                resp.Body = ByteString.CopyFrom(r.Body);
                return resp;

            case string s:
                resp.Headers["content-type"] = "text/plain; charset=utf-8";
                resp.Body = ByteString.CopyFrom(s, Encoding.UTF8);
                return resp;

            default:
                resp.Headers["content-type"] = "application/json";
                resp.Body = ByteString.CopyFrom(JsonSerializer.Serialize(result), Encoding.UTF8);
                return resp;
        }
    }

    private static InvocationResponse ErrorResponse(string invocationId, int status, string message)
    {
        var resp = new InvocationResponse
        {
            InvocationId = invocationId,
            StatusCode = status,
            Body = ByteString.CopyFromUtf8(message),
        };
        resp.Headers["content-type"] = "text/plain; charset=utf-8";
        return resp;
    }
}
