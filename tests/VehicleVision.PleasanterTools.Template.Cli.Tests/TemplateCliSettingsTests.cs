using VehicleVision.PleasanterTools.Core.Cli;
using VehicleVision.PleasanterTools.Core.Contracts;
using VehicleVision.PleasanterTools.DotNetClient;

namespace VehicleVision.PleasanterTools.Template.Cli.Tests;

public sealed class TemplateCliSettingsTests
{
    [Fact]
    public async Task APIキーはファイルから読める()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "key-from-file\n");

            var (exitCode, _, options) = await RunCheckAsync(new()
            {
                [PleasanterEnvironmentNames.BaseUrl] = "http://pleasanter.example.invalid",
                [PleasanterEnvironmentNames.ApiKeyFile] = path,
                [PleasanterEnvironmentNames.AllowInsecureHttp] = "true",
                [PleasanterEnvironmentNames.ServerVersion] = "1.4.0.0",
            });

            Assert.Equal(0, exitCode);
            Assert.Equal("key-from-file", options!.ApiKey);
            Assert.True(options.AllowInsecureHttp);
            Assert.Equal(new Version(1, 4, 0, 0), options.ServerVersion);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("https://e.invalid", "key", "key.txt", null)]
    [InlineData("http://pleasanter.example.invalid", "key", null, null)]
    [InlineData("https://e.invalid", "key", null, "latest")]
    [InlineData("https://e.invalid", null, null, null)]
    public async Task 接続設定の不備は接続せずに終了コード2にする(
        string baseUrl,
        string? apiKey,
        string? apiKeyFile,
        string? serverVersion)
    {
        var (exitCode, error, options) = await RunCheckAsync(new()
        {
            [PleasanterEnvironmentNames.BaseUrl] = baseUrl,
            [PleasanterEnvironmentNames.ApiKey] = apiKey,
            [PleasanterEnvironmentNames.ApiKeyFile] = apiKeyFile,
            [PleasanterEnvironmentNames.ServerVersion] = serverVersion,
        });

        Assert.Equal(2, exitCode);
        Assert.StartsWith("[ERROR] ", error);
        Assert.Null(options);
    }

    private static async Task<(int ExitCode, string Error, PleasanterOptions? Options)> RunCheckAsync(
        Dictionary<string, string?> environment)
    {
        PleasanterOptions? used = null;
        var tool = TemplateCli.CreateTool();
        var handlers = TemplateCli.CreateHandlers(tool, (options, _) =>
        {
            used = options;
            return Task.FromResult(true);
        });
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await CliApplication.RunAsync(
            tool,
            handlers,
            ["check"],
            stdout,
            stderr,
            TextReader.Null,
            name => environment.GetValueOrDefault(name),
            CancellationToken.None);

        return (exitCode, stderr.ToString(), used);
    }
}
