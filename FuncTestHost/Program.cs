using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FuncTestHost.Grpc;
using Grpc.Net.Client;

// --- Pick a free TCP port for the worker gRPC server ---
static int GetFreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

var workerPort = GetFreePort();
var workerUrl = $"http://127.0.0.1:{workerPort}";

// --- Launch the worker child process ---
var workerProjectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
    "..", "..", "..", "..", "FuncTestWorker"));

Console.WriteLine($"[host] starting worker (grpc port={workerPort})...");

var psi = new ProcessStartInfo
{
    FileName = "dotnet",
    WorkingDirectory = workerProjectDir,
    UseShellExecute = false,
};
psi.ArgumentList.Add("run");
psi.ArgumentList.Add("--project");
psi.ArgumentList.Add(workerProjectDir);
psi.ArgumentList.Add("--");
psi.ArgumentList.Add("--host");
psi.ArgumentList.Add("127.0.0.1");
psi.ArgumentList.Add("--port");
psi.ArgumentList.Add(workerPort.ToString());
psi.ArgumentList.Add("--workerId");
psi.ArgumentList.Add(Guid.NewGuid().ToString());

var workerProcess = Process.Start(psi)
    ?? throw new InvalidOperationException("Failed to start worker process.");

AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { if (!workerProcess.HasExited) workerProcess.Kill(true); } catch { } };
Console.CancelKeyPress += (_, _) => { try { if (!workerProcess.HasExited) workerProcess.Kill(true); } catch { } };

// --- Connect to the worker gRPC server (retry until it is up) ---
var channel = GrpcChannel.ForAddress(workerUrl);
var client = new Worker.WorkerClient(channel);

InitResponse? initResponse = null;
var deadline = DateTime.UtcNow.AddSeconds(60);
while (DateTime.UtcNow < deadline)
{
    try
    {
        initResponse = await client.InitAsync(new InitRequest { HostVersion = "functesthost-1.0" });
        break;
    }
    catch
    {
        await Task.Delay(500);
    }
}
if (initResponse is null)
    throw new InvalidOperationException("Worker did not come online within timeout.");

Console.WriteLine($"[host] worker online: id={initResponse.WorkerId} version={initResponse.WorkerVersion}");

// --- Build the HTTP front-end that forwards requests to the worker over gRPC ---
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(client);
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

var httpPort = Environment.GetEnvironmentVariable("FUNCTEST_HOST_PORT") ?? "7071";
var httpsPort = Environment.GetEnvironmentVariable("FUNCTEST_HOST_HTTPS_PORT") ?? "7072";
builder.WebHost.UseUrls(
    $"http://127.0.0.1:{httpPort}",
    $"https://127.0.0.1:{httpsPort}");

var app = builder.Build();
app.UseHttpsRedirection();

app.Map("/{**path}", async (HttpContext ctx, Worker.WorkerClient rpc) =>
{
    using var ms = new MemoryStream();
    await ctx.Request.Body.CopyToAsync(ms);

    var req = new InvocationRequest
    {
        InvocationId = Guid.NewGuid().ToString(),
        Method = ctx.Request.Method,
        Path = ctx.Request.Path.Value ?? "/",
        Query = ctx.Request.QueryString.Value ?? string.Empty,
        Body = Google.Protobuf.ByteString.CopyFrom(ms.ToArray()),
    };
    foreach (var h in ctx.Request.Headers)
        req.Headers[h.Key] = h.Value.ToString();

    app.Logger.LogInformation("[host] -> worker {Method} {Path} (id={Id})",
        req.Method, req.Path, req.InvocationId);

    InvocationResponse resp;
    try
    {
        resp = await rpc.InvokeAsync(req);
    }
    catch (Exception ex)
    {
        ctx.Response.StatusCode = 502;
        await ctx.Response.WriteAsync($"Worker invocation failed: {ex.Message}");
        return;
    }

    ctx.Response.StatusCode = resp.StatusCode == 0 ? 200 : resp.StatusCode;
    foreach (var h in resp.Headers)
        ctx.Response.Headers[h.Key] = h.Value;
    if (resp.Body.Length > 0)
        await ctx.Response.Body.WriteAsync(resp.Body.ToByteArray());
});

Console.WriteLine($"[host] listening on http://127.0.0.1:{httpPort} and https://127.0.0.1:{httpsPort}");
app.Run();
