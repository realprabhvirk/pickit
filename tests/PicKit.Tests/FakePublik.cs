using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PicKit.Core.Publik;

namespace PicKit.Tests;

/// <summary>Stands in for publik on this PC. Tests must never contact the real one.</summary>
internal sealed class FakePublik : IDisposable
{
    public const string Token = "pat_test";

    private readonly HttpListener _listener = new();

    public FakePublik()
    {
        Folder = Path.Combine(Path.GetTempPath(), "PicKitTests", $"publik-{Guid.NewGuid():N}");
        var port = FreePort();
        Origin = new Uri($"http://127.0.0.1:{port}");
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);

        Answers["/api/v1/installs"] = _ => (201, $$"""{"key":"pk_test","install_id":"{{Guid.NewGuid()}}","embed_url":"{{Origin}}embed/claim/abc"}""");
        Answers["/api/v1/wallet"] = _ => IsClaimed
            ? (200, """{"claim_state":"claimed"}""")
            : (200, $$"""{"claim_state":"anonymous","embed_url":"{{Origin}}embed/claim/abc"}""");
        Answers["/api/v1/telemetry"] = _ => (204, string.Empty);
        Answers["/api/report"] = _ => (200, """{"ok":true,"statusPath":"/reports/test"}""");
    }

    public Uri Origin { get; }

    public string Folder { get; }

    public PublikFolder Files => new(Folder);

    public bool IsClaimed { get; set; }

    public ConcurrentDictionary<string, Func<Request, (int Status, string Body)>> Answers { get; } = [];

    public ConcurrentQueue<Request> Requests { get; } = [];

    public PublikClient CreateClient(string token = Token) => new(Origin, Files, token);

    public IReadOnlyList<Request> To(string path) => [.. Requests.Where(request => request.Path == path)];

    public void SaveCredential(string key = "pk_saved")
    {
        var path = Files.CredentialPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new JsonObject { ["key"] = key, ["install_id"] = Guid.NewGuid().ToString() }.ToJsonString());
    }

    public void Dispose()
    {
        _listener.Close();
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // Passing the gate starts counting in the background, which may still have a file open.
        }
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                var request = new Request(
                    context.Request.Url!.AbsolutePath,
                    context.Request.Headers["Authorization"],
                    context.Request.ContentType,
                    body.ToArray());
                Requests.Enqueue(request);

                var (status, text) = Answers.TryGetValue(request.Path, out var answer) ? answer(request) : (404, "{}");
                context.Response.StatusCode = status;
                if (text.Length > 0)
                {
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
                }

                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
        }
    }

    internal sealed record Request(string Path, string? Authorization, string? ContentType, byte[] Body)
    {
        public string Text => Encoding.UTF8.GetString(Body);

        public JsonObject Json => JsonNode.Parse(Text)!.AsObject();
    }
}
