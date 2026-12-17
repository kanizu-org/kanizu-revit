using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace RevitGeoSuite.Core.Tests;

public sealed class TestHostInstallerTests
{
    private static readonly string[] TestHostProjects = { "RevitGeoSuite.TestHost", "RevitGeoSuite.TestHost.Loader" };

    [Fact]
    public void Install_test_host_builds_every_project_for_the_requested_revit_year()
    {
        string script = Script();

        // Without -p:RevitYear, MSBuild falls back to Revit 2024 (net48) whatever -RevitYear chose.
        Match loop = Regex.Match(script, @"foreach \(\$name in (?<names>[^)]*)\)\s*\{\s*(?<build>& \$dotnet build [^\r\n]*)");
        Assert.True(loop.Success, "Install-TestHost.ps1 no longer builds the test host projects in one loop.");
        Assert.Equal(TestHostProjects, Regex.Matches(loop.Groups["names"].Value, "'([^']+)'").Cast<Match>().Select(m => m.Groups[1].Value));
        Assert.Contains("-p:RevitYear=$RevitYear", loop.Groups["build"].Value, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Matches(script, @"& \$dotnet build ").Count);
    }

    [Theory]
    [InlineData("2024", "net48")]
    [InlineData("2027", "net10.0-windows")]
    public void Install_test_host_copies_from_the_folder_that_holds_the_requested_years_build(string revitYear, string targetFramework)
    {
        XNamespace none = XNamespace.None;
        XDocument root = XDocument.Load(TestPaths.GetRepoPath("Directory.Build.props"));
        XElement yearGroup = root.Root!.Elements(none + "PropertyGroup")
            .Single(group => (string?)group.Attribute("Condition") == $"'$(RevitYear)' == '{revitYear}'");
        Assert.Equal(targetFramework, (string?)yearGroup.Element(none + "RevitTargetFramework"));
        Assert.Contains(
            root.Root.Elements(none + "PropertyGroup").Where(group => group.Attribute("Condition") is null),
            group => (string?)group.Element(none + "AppendTargetFrameworkToOutputPath") == "false");

        // Every year builds the test host into the same framework-free folder, so the folder holds
        // exactly the build -p:RevitYear just made: net48 for 2024, net10.0-windows for 2027.
        XDocument tests = XDocument.Load(TestPaths.GetRepoPath(Path.Combine("tests", "Directory.Build.props")));
        Assert.Equal(@"$(RepositoryRoot)bin\Tests\$(MSBuildProjectName)\", (string?)tests.Descendants(none + "OutputPath").Single());

        string script = Script();
        Assert.Contains(@"""bin\Tests\RevitGeoSuite.TestHost\$file""", script, StringComparison.Ordinal);
        Assert.Contains(@"'bin\Tests\RevitGeoSuite.TestHost.Loader\RevitGeoSuite.TestHost.Loader.dll'", script, StringComparison.Ordinal);
        Assert.Matches(@"foreach \(\$file in 'RevitGeoSuite\.TestHost\.dll', 'Newtonsoft\.Json\.dll'\)", script);
    }

    [Fact]
    public void Install_test_host_replaces_an_installed_loader_unless_its_bytes_match_the_fresh_build()
    {
        string script = Script();

        // The net48 (2024) and net10.0-windows (2027) loaders both carry FileVersion 1.0.0.0, so a
        // FileVersion match would keep the other framework's loader beside this year's test host.
        Match skip = Regex.Match(script, @"\r?\nif \((?<condition>[^)]*)\) \{\s*Write-Host ""Loader [^\r\n]*already installed");
        Assert.True(skip.Success, "Install-TestHost.ps1 no longer decides in one place whether to keep the installed loader.");
        Assert.Equal("$oldHash -eq $newHash", skip.Groups["condition"].Value);
        Assert.Matches(@"\$newHash = \(Get-FileHash -LiteralPath \$builtLoader -Algorithm SHA256\)\.Hash", script);
        Assert.Matches(@"\$oldHash = if \(Test-Path -LiteralPath \$loader\) \{ \(Get-FileHash -LiteralPath \$loader -Algorithm SHA256\)\.Hash \}", script);
        Assert.DoesNotContain("FileVersion", script.Substring(skip.Index), StringComparison.Ordinal);
        Assert.Matches(@"Copy-Item -LiteralPath \$builtLoader -Destination \$loader -Force", script);
    }

    private static string Script() =>
        File.ReadAllText(TestPaths.GetRepoPath(Path.Combine("tests", "RevitUiTests", "Install-TestHost.ps1")));
}
