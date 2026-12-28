using VehicleVision.PleasanterTools.Core.Cli;
using VehicleVision.PleasanterTools.Template.Cli;

// 接続確認だけを行う最小の CLI。ツールの実体は TemplateCli へ足す。
// 接続先は環境変数 VVPT_PLEASANTER_BASE_URL と、VVPT_PLEASANTER_API_KEY か _API_KEY_FILE で渡す。
var tool = TemplateCli.CreateTool();
return await CliApplication.RunWithConsoleAsync(tool, TemplateCli.CreateHandlers(tool), args);
