using Crimson.Providers.Ubisoft;

namespace Crimson.Tests.Ubisoft;

public class UbisoftProcessTests
{
    [Fact]
    public async Task GameSeesTheStarterEnvironment()
    {
        var command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var output = Path.Combine(Path.GetTempPath(), $"crimson-ubisoft-env-{Guid.NewGuid():N}.txt");
        try
        {
            using var process = new UbisoftProcess();
            // %VAR% is expanded by the child, so the file records the environment the game would receive.
            process.Start(command, $"/c echo %UPLAY_ARGUMENTS%,%UPC_GAME_STARTER_RUNNING%> \"{output}\"", Path.GetDirectoryName(command)!);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await process.WaitForExit(timeout.Token);
            Assert.Equal("-uplay_overlay_no_ui,TRUE", File.ReadAllText(output).Trim());
        }
        finally { File.Delete(output); }
    }
}
