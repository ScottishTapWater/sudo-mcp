using System.Diagnostics;
using System.Text.Json;

namespace SudoMcp.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class ConfigurationWatchTests
{
    [Fact]
    public async Task InitialisingServerDoesNotCreateInotifyWatches()
    {
        if (!OperatingSystem.IsLinux())
            return;

        DirectoryInfo root = Directory.CreateTempSubdirectory();
        using Process server = new()
        {
            StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SudoMcp"))
            {
                WorkingDirectory = root.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            }
        };

        try
        {
            root.CreateSubdirectory("repos/project/src");
            server.StartInfo.Environment.Remove("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE");
            server.StartInfo.Environment.Remove("DOTNET_USE_POLLING_FILE_WATCHER");
            server.Start();
            try
            {
                await server.StandardInput.WriteLineAsync("""
                    {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
                    """);
                string? reply = await server.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.NotNull(reply);
                using JsonDocument response = JsonDocument.Parse(reply);
                Assert.True(response.RootElement.TryGetProperty("result", out _));

                // The server has loaded its configuration and is waiting for the next request.
                string descriptors = $"/proc/{server.Id}/fdinfo";
                Assert.DoesNotContain(Directory.EnumerateFiles(descriptors).SelectMany(File.ReadLines),
                    line => line.StartsWith("inotify wd:", StringComparison.Ordinal));
            }
            finally
            {
                if (!server.HasExited)
                    server.Kill();
                await server.WaitForExitAsync();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
