using VehicleVision.PleasanterTools.Core.Cli;
using VehicleVision.PleasanterTools.Core.Contracts;
using VehicleVision.PleasanterTools.DotNetClient;
using VehicleVision.PleasanterTools.Template.Core;

namespace VehicleVision.PleasanterTools.Template.Cli;

/// <summary>接続先へ接続できたかを返す。試験では通信をせずに差し替える。</summary>
public delegate Task<bool> ConnectionCheck(PleasanterOptions options, CancellationToken cancellationToken);

/// <summary>
/// コマンドの定義と処理。引数の解析・ヘルプ・出力・終了コードは、製品群の CLI の共通仕様
/// （Core の _documents/CLIの共通仕様書.md）を実装した Core.Cli に任せる。
/// </summary>
public static class TemplateCli
{
    private const string CheckName = "check";

    public static ToolSpec CreateTool() => new(
        "VehicleVision.PleasanterTools.Template",
        "Check the connection to Pleasanter.",
        typeof(PleasanterClientFactory).Assembly.GetName().Version!.ToString(3),
        [
            new CommandSpec(CheckName, "Check the connection to Pleasanter.", []),
            CompletionCommand.Spec,
        ],
        [StandardOptions.Json]);

    public static IReadOnlyDictionary<string, CommandHandler> CreateHandlers(
        ToolSpec tool,
        ConnectionCheck? connectionCheck = null)
    {
        var check = connectionCheck ?? ConnectAsync;
        return new Dictionary<string, CommandHandler>
        {
            [CheckName] = (context, cancellationToken) => CheckAsync(context, check, cancellationToken),
            [CompletionCommand.Name] = CompletionCommand.CreateHandler(tool),
        };
    }

    private static async Task<int> CheckAsync(
        CommandContext context,
        ConnectionCheck connectionCheck,
        CancellationToken cancellationToken)
    {
        var options = ReadOptions(context.GetEnvironmentVariable);
        var connected = await connectionCheck(options, cancellationToken);
        var exitCode = connected ? ExitCodeValues.Success : ExitCodeValues.Failure;
        const string failure = "Connection failed.";

        if (!connected)
        {
            context.Output.Error(failure);
        }

        if (context.Options.Flag(StandardOptions.JsonName))
        {
            CliIssue[] errors = connected ? [] : [new CliIssue("ConnectionFailed", failure)];
            context.Output.WriteJson(CheckName, connected, exitCode, errors, []);
        }
        else if (connected)
        {
            context.Output.Ok("Connected.");
        }

        return exitCode;
    }

    private static async Task<bool> ConnectAsync(PleasanterOptions options, CancellationToken cancellationToken)
    {
        using var factory = new PleasanterClientFactory();
        return await factory.Create(options).CheckConnectionAsync(cancellationToken);
    }

    // PleasanterOptions.FromEnvironment() は API_KEY_FILE を読まないので、ここで組み立てる。
    // DotNetClient の例外の文言は ASCII ではないため、そのまま出さずに言い換える
    private static PleasanterOptions ReadOptions(Func<string, string?> getEnvironmentVariable)
    {
        var baseUrl = getEnvironmentVariable(PleasanterEnvironmentNames.BaseUrl);
        if (string.IsNullOrEmpty(baseUrl))
        {
            throw new UsageException($"Environment variable {PleasanterEnvironmentNames.BaseUrl} is not set.");
        }

        var apiKey = PleasanterApiKey.Resolve(getEnvironmentVariable);
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new UsageException(
                $"Environment variable {PleasanterEnvironmentNames.ApiKey} or {PleasanterEnvironmentNames.ApiKeyFile} is not set.");
        }

        Version? serverVersion = null;
        var serverVersionText = getEnvironmentVariable(PleasanterEnvironmentNames.ServerVersion);
        if (!string.IsNullOrEmpty(serverVersionText) && !Version.TryParse(serverVersionText, out serverVersion))
        {
            throw new UsageException(
                $"Environment variable {PleasanterEnvironmentNames.ServerVersion} is not a valid version.");
        }

        var options = new PleasanterOptions
        {
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            AllowInsecureHttp = string.Equals(
                getEnvironmentVariable(PleasanterEnvironmentNames.AllowInsecureHttp),
                "true",
                StringComparison.OrdinalIgnoreCase),
            ServerVersion = serverVersion,
        };

        try
        {
            options.Validate();
        }
        catch (ArgumentException)
        {
            throw new UsageException(
                $"Invalid connection settings. {PleasanterEnvironmentNames.BaseUrl} must be an absolute https URL "
                + $"(http is allowed for loopback, or with {PleasanterEnvironmentNames.AllowInsecureHttp}=true).");
        }

        return options;
    }
}
