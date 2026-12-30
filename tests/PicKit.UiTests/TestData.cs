using System.IO;
using System.Runtime.CompilerServices;
using PicKit.Core.Diagnostics;
using PicKit.Core.Publik;

namespace PicKit.UiTests;

/// <summary>Keeps everything the tests log or store away from the user's own PicKit data.</summary>
internal static class TestData
{
#pragma warning disable CA2255 // This has to run before any test touches the log.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void RedirectAppData()
    {
        var folder = Path.Combine(Path.GetTempPath(), "PicKitTests", $"data-{Environment.ProcessId}");
        AppPaths.Data = folder;
        PublikFolder.DefaultRoot = Path.Combine(folder, "publik");

        // Nothing listens here, so a test that forgets its fake publik can't reach the real one.
        PublikClient.DefaultOrigin = new Uri("http://127.0.0.1:9");
        foreach (var name in new[] { "DO_NOT_TRACK", "PUBLIK_TELEMETRY", "PUBLIK_API_KEY", "PUBLIK_APP_TOKEN" })
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // Scratch space in the temp folder, which Windows can clear later.
            }
        };
    }
}
