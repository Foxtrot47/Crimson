using System.Security.Cryptography.X509Certificates;
using Crimson.Providers.Ea;

namespace Crimson.Tests.Ea;

public sealed class EaWindowsTests
{
    [Fact]
    public void The_access_drm_hash_matches_the_library_that_checks_it()
    {
        var inputs = new EaMachineInputs("Board Co", "B-1", "Bios Co", "", 1, "", "GenuineIntel", 1, 1, "CPU", "disk", []);
        // SHA-1 of "Board Co;B-1;PC;Bios Co;;20240102030405.000000+060;00330-1;", each byte in hexadecimal without padding.
        Assert.Equal("3d65a19a8ec418b43119866ce6146abc375244",
            EaMachineProbe.AccessDrmHash(inputs, "PC", "20240102030405.000000+060", "00330-1"));
        Assert.Throws<IOException>(() => EaMachineProbe.AccessDrmHash(inputs, "PC", "", "00330-1"));
    }

    [Theory]
    [InlineData("CN=Electronic Arts, OU=Synthetic, O=Electronic Arts, L=Redwood City, C=US", true)]
    [InlineData("CN=\"Electronic Arts, Inc.\", OU=EAC, O=\"Electronic Arts, Inc.\", C=US", true)]
    [InlineData("CN=Electronic Arts, O=Electronic Arts Impostor LLC, C=US", false)]
    [InlineData("CN=\"O=Electronic Arts\", O=Someone Else, C=US", false)]
    [InlineData("CN=Electronic Arts, C=US", false)]
    public void Only_EAs_own_organization_may_sign_the_setup_program(string subject, bool trusted) =>
        Assert.Equal(trusted, EaInstallPlatform.IsEa(new X500DistinguishedName(subject)));

    [Fact]
    public async Task Signature_checks_work_when_Crimson_was_started_from_another_PowerShell_version()
    {
        var modules = Directory.CreateTempSubdirectory("crimson-ea-modules-");
        var inherited = Environment.GetEnvironmentVariable("PSModulePath");
        try
        {
            var module = modules.CreateSubdirectory("Microsoft.PowerShell.Security");
            await File.WriteAllTextAsync(Path.Combine(module.FullName, "Microsoft.PowerShell.Security.psd1"),
                "@{ ModuleVersion = '7.0.0.0'; PowerShellVersion = '7.0'; CmdletsToExport = 'Get-AuthenticodeSignature' }");
            Environment.SetEnvironmentVariable("PSModulePath", modules.FullName + Path.PathSeparator + inherited);

            var status = await EaWindows.PowerShell(
                "$ErrorActionPreference = 'Stop'; (Get-AuthenticodeSignature -LiteralPath $env:CRIMSON_EA_FILE).Status",
                CancellationToken.None, Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));

            Assert.Equal("Valid", status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", inherited);
            modules.Delete(recursive: true);
        }
    }
}
