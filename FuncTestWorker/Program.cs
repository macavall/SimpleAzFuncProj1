using System.Text;
using FuncTestHost.Grpc;
using Google.Protobuf;
using Grpc.Core;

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

var builder = WebApplication.CreateBuilder();
builder.Services.AddGrpc();
builder.Services.AddSingleton(new WorkerIdentity(workerId));
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(port, lo => lo.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2);
});

var app = builder.Build();
app.MapGrpcService<WorkerServiceImpl>();
app.MapGet("/", () => "FuncTestWorker gRPC endpoint. Use gRPC to invoke.");
app.Run();

public sealed record WorkerIdentity(string Id);

public class WorkerServiceImpl : Worker.WorkerBase
{
    private readonly WorkerIdentity _identity;
    private readonly ILogger<WorkerServiceImpl> _logger;

    public WorkerServiceImpl(WorkerIdentity identity, ILogger<WorkerServiceImpl> logger)
    {
        _identity = identity;
        _logger = logger;
    }

    public override Task<InitResponse> Init(InitRequest request, ServerCallContext context)
    {
        _logger.LogInformation("[worker] Init from host version {Version}", request.HostVersion);
        return Task.FromResult(new InitResponse
        {
            WorkerId = _identity.Id,
            WorkerVersion = "functestworker-1.0",
        });
    }

    public override Task<InvocationResponse> Invoke(InvocationRequest request, ServerCallContext context)
    {
        _logger.LogInformation("[worker] Invoke {Method} {Path} (id={Id})",
            request.Method, request.Path, request.InvocationId);

        // Simple demo handler: return JSON describing the request.
        var bodyText = request.Body.Length > 0 ? request.Body.ToStringUtf8() : string.Empty;
        var payload = $"{{\"worker\":\"{_identity.Id}\",\"method\":\"{request.Method}\"," +
                      $"\"path\":\"{request.Path}\",\"query\":\"{request.Query}\"," +
                      $"\"bodyLength\":{request.Body.Length},\"echoBody\":\"{bodyText.Replace("\"", "\\\"")}\"}}";

        var resp = new InvocationResponse
        {
            InvocationId = request.InvocationId,
            StatusCode = 200,
            Body = ByteString.CopyFrom(payload, Encoding.UTF8),
        };
        resp.Headers["content-type"] = "application/json";
        return Task.FromResult(resp);
    }
}
