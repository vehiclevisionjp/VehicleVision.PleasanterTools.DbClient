using VehicleVision.PleasanterTools.Core.Cli.Testing;
using VehicleVision.PleasanterTools.Core.Contracts;
using VehicleVision.PleasanterTools.DotNetClient;

namespace VehicleVision.PleasanterTools.Template.Cli.Tests;

public sealed class TemplateCliContractTests : CliContractTests
{
    private const string Secret = "secret-api-key";

    private static readonly Dictionary<string, string> Settings = new()
    {
        [PleasanterEnvironmentNames.BaseUrl] = "https://pleasanter.example.invalid",
        [PleasanterEnvironmentNames.ApiKey] = Secret,
    };

    protected override CliContract CreateContract()
    {
        // BaseUrl のホスト名で接続の成否を切り替え、通信はしない
        ConnectionCheck connection = (options, _) => Task.FromResult(!options.BaseUrl.Contains("down"));
        var tool = TemplateCli.CreateTool();
        var down = new Dictionary<string, string>(Settings)
        {
            [PleasanterEnvironmentNames.BaseUrl] = "https://down.example.invalid",
        };

        return new CliContract
        {
            Name = tool.Name,
            Tool = tool,
            Run = CliContract.RunnerFor(tool, TemplateCli.CreateHandlers(tool, connection), null),
            Scenarios =
            [
                new CliScenario { Name = "help", Args = ["--help"], Outcome = CliOutcome.Success },
                new CliScenario
                {
                    Name = "version-json", Args = ["--version", "--json"], Outcome = CliOutcome.Success,
                    Json = CliJsonKind.Version,
                },
                new CliScenario
                {
                    Name = "check", Args = ["check"], Outcome = CliOutcome.Success, Environment = Settings,
                    RequiresOkLine = true, Secrets = [Secret],
                },
                new CliScenario
                {
                    Name = "check-json", Args = ["check", "--json"], Outcome = CliOutcome.Success,
                    Environment = Settings, Json = CliJsonKind.Result, Command = "check", Secrets = [Secret],
                },
                new CliScenario
                {
                    Name = "check-failed", Args = ["check"], Outcome = CliOutcome.Failed, Environment = down,
                    RequiresErrorLine = true, Secrets = [Secret],
                },
                new CliScenario
                {
                    Name = "check-failed-json", Args = ["check", "--json"], Outcome = CliOutcome.Failed,
                    Environment = down, Json = CliJsonKind.Result, Command = "check", RequiresErrorLine = true,
                    Secrets = [Secret],
                },
                new CliScenario
                {
                    Name = "check-no-settings", Args = ["check", "--json"], Outcome = CliOutcome.UsageError,
                    Json = CliJsonKind.Result, Command = "check", RequiresErrorLine = true,
                },
                new CliScenario
                {
                    Name = "unknown-command", Args = ["unknown"], Outcome = CliOutcome.UsageError,
                    RequiresErrorLine = true,
                },
            ],
            ArgumentForms =
            [
                new CliArgumentForms
                {
                    Name = "json", Forms = [["check", "--json"], ["check", "/json"]], Environment = Settings,
                },
            ],
        };
    }
}
