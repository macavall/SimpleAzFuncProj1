using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FuncTestHost.Grpc;
using Grpc.Net.Client;

internal class Program
{
    private static async Task Main(string[] args)
    {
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
        Console.WriteLine($"[host] worker reported {initResponse.Functions.Count} function(s):");
        foreach (var f in initResponse.Functions)
            Console.WriteLine($"  - {f.Name}  [{string.Join(",", f.Methods)}]  route={f.Route}");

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

        // Map each discovered function to a real ASP.NET Core route.
        // Azure Functions-style "{name?}" maps directly to ASP.NET "{name?}".
        foreach (var fn in initResponse.Functions)
        {
            var route = "/" + fn.Route.TrimStart('/');
            var functionName = fn.Name;
            var allowedMethods = new HashSet<string>(fn.Methods, StringComparer.OrdinalIgnoreCase);

            app.Map(route, async (ctx) =>
            {
                if (allowedMethods.Count > 0 && !allowedMethods.Contains(ctx.Request.Method))
                {
                    ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }

                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms);

                var req = new InvocationRequest
                {
                    InvocationId = Guid.NewGuid().ToString(),
                    FunctionName = functionName,
                    Method = ctx.Request.Method,
                    Path = ctx.Request.Path.Value ?? "/",
                    Query = ctx.Request.QueryString.Value ?? string.Empty,
                    Body = Google.Protobuf.ByteString.CopyFrom(ms.ToArray()),
                };
                foreach (var h in ctx.Request.Headers)
                    req.Headers[h.Key] = h.Value.ToString();

                // Pass route values (e.g. {name}) as route_params.
                foreach (var rv in ctx.Request.RouteValues)
                    if (rv.Value is not null)
                        req.RouteParams[rv.Key] = rv.Value.ToString()!;

                app.Logger.LogInformation("[host] -> worker function={Name} {Method} {Path} (id={Id})",
                    functionName, req.Method, req.Path, req.InvocationId);

                InvocationResponse resp;
                try
                {
                    resp = await client.InvokeAsync(req);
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
        }

        // Friendly root page listing registered functions.
        app.MapGet("/", () =>
        {
            var lines = initResponse.Functions
                .Select(f => $"{string.Join(",", f.Methods),-20}  /{f.Route}  ({f.Name})");
            return Results.Text("FuncTestHost — registered functions:\n\n" + string.Join("\n", lines));
        });

        Console.WriteLine($"[host] listening on http://127.0.0.1:{httpPort} and https://127.0.0.1:{httpsPort}");
        app.Run();
    }
}