using System.Text;
using FluentAssertions;

namespace osync.Tests.UnitTests;

public class PowerShellCompletionTests
{
    // The oldest osync format: no header, cmdlet-style completer (no -Native), `ollama ls`
    private const string OldestBlock = """
        # Function to get list of local Ollama models using osync
        function Get-OllamaModels {
            $output = ollama ls 2>$null
            $output | Select-Object -Skip 1 | ForEach-Object { ($_ -split '\s+')[0] }
        }

        # Register argument completer for osync
        Register-ArgumentCompleter -CommandName osync -ParameterName Model -ScriptBlock {
            param($commandName, $parameterName, $wordToComplete, $commandAst, $fakeBoundParameters)
            Get-OllamaModels | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: {$_}")
            }
        }
        """;

    // A later format: header without "- START", no END marker
    private const string HeaderBlock = """
        # osync PowerShell completion
        # Function to get list of local Ollama models using osync
        function Get-OsyncModels {
            $args = @("ls")
            $output = & osync $args 2>$null
            return $output | Select-Object -Skip 3
        }

        # Register argument completer for osync
        Register-ArgumentCompleter -CommandName osync -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            # a } in a comment and '}' "{" in strings do not end the block
            Get-OsyncModels | Where-Object { $_ -like "$wordToComplete*" }
        }
        """;

    private const string UserBefore = "Import-Module posh-git\n$env:EDITOR = 'code'\n";
    private const string UserAfter = "function prompt { \"PS> \" }\n# my own comment\n";

    private static string N(string s) => s.Replace("\r\n", "\n");

    [Fact]
    public void RemoveBlocks_RemovesLegacyCopiesAndKeepsUserCode()
    {
        var profile = UserBefore + "\n" + OldestBlock + "\n\n" + HeaderBlock + "\n" + HeaderBlock + "\n\n" + UserAfter;

        var cleaned = N(PowerShellCompletion.RemoveBlocks(N(profile), out int removed));

        removed.Should().Be(3);
        PowerShellCompletion.CountCompleters(cleaned).Should().Be(0);
        cleaned.Should().NotContain("Get-OllamaModels").And.NotContain("Get-OsyncModels").And.NotContain("osync");
        cleaned.Should().Contain("Import-Module posh-git").And.Contain("$env:EDITOR = 'code'")
            .And.Contain("function prompt { \"PS> \" }").And.Contain("# my own comment");
        cleaned.Should().NotContain("\n\n\n");
    }

    [Fact]
    public void RemoveBlocks_RemovesCurrentBlockByMarkers()
    {
        var profile = UserBefore + "\n" + PowerShellCompletion.Script + "\n" + UserAfter;

        var cleaned = N(PowerShellCompletion.RemoveBlocks(N(profile), out int removed));

        removed.Should().Be(1);
        cleaned.Should().Be(UserBefore + "\n" + UserAfter);
    }

    [Fact]
    public void RemoveBlocks_LeavesProfileWithoutOsyncUntouched()
    {
        var profile = UserBefore + UserAfter;
        PowerShellCompletion.RemoveBlocks(profile, out int removed).Should().Be(profile);
        removed.Should().Be(0);
    }

    [Fact]
    public void RemoveBlocks_KeepsUserCompleterForOtherCommands()
    {
        var profile = "Register-ArgumentCompleter -Native -CommandName osync-helper -ScriptBlock { 'x' }\n" +
                      "Register-ArgumentCompleter -Native -CommandName git -ScriptBlock { 'y' }\n";
        PowerShellCompletion.RemoveBlocks(profile, out int removed).Should().Be(profile);
        removed.Should().Be(0);
    }

    [Fact]
    public void RemoveBlocks_CompleterWithScriptBlockVariable_RemovesTheStatementLine()
    {
        var profile = "$keep = 1\n# Register argument completer for osync\nRegister-ArgumentCompleter -CommandName osync -ScriptBlock $completer\n$after = 2\n";

        var cleaned = PowerShellCompletion.RemoveBlocks(profile, out int removed);

        removed.Should().Be(1);
        cleaned.Should().Be("$keep = 1\n$after = 2\n");
    }

    [Fact]
    public void RemoveBlocks_UnbalancedBlock_IsLeftAlone()
    {
        var profile = "Register-ArgumentCompleter -CommandName osync -ScriptBlock {\n  'never closed'\n";
        PowerShellCompletion.RemoveBlocks(profile, out int removed).Should().Be(profile);
        removed.Should().Be(0);
    }

    [Fact]
    public void Install_WritesExactlyOneNativeBlock()
    {
        var profile = UserBefore + "\n" + OldestBlock + "\n" + HeaderBlock + "\n" + PowerShellCompletion.Script + "\n" + UserAfter;

        var installed = PowerShellCompletion.Install(N(profile), out int removed);

        removed.Should().Be(3);
        PowerShellCompletion.HasCurrentBlock(installed).Should().BeTrue();
        PowerShellCompletion.CountCompleters(installed).Should().Be(1);
        N(installed).Should().StartWith(UserBefore).And.Contain(UserAfter);

        // Idempotent
        PowerShellCompletion.Install(installed, out int again).Should().Be(installed);
        again.Should().Be(1);
    }

    [Fact]
    public void Install_EmptyProfile_GetsOnlyTheBlock()
    {
        var installed = PowerShellCompletion.Install("", out int removed);
        removed.Should().Be(0);
        installed.Should().StartWith(PowerShellCompletion.StartMarker);
        PowerShellCompletion.HasCurrentBlock(installed).Should().BeTrue();
    }

    [Fact]
    public void Install_KeepsCrlfLineEndings()
    {
        var profile = "Import-Module posh-git\r\n" + OldestBlock.Replace("\n", "\r\n") + "\r\n";
        var installed = PowerShellCompletion.Install(profile, out _);
        installed.Replace("\r\n", "").Should().NotContain("\n");
    }

    [Fact]
    public void HasCurrentBlock_FalseWhenLegacyBlockRemains()
    {
        PowerShellCompletion.HasCurrentBlock(PowerShellCompletion.Script).Should().BeTrue();
        PowerShellCompletion.HasCurrentBlock(PowerShellCompletion.Script + "\n" + HeaderBlock).Should().BeFalse();
        PowerShellCompletion.HasCurrentBlock(HeaderBlock).Should().BeFalse();
    }

    [Fact]
    public void Script_IsNativeAndDoesNotAssignAutomaticArgs()
    {
        PowerShellCompletion.Script.Should().Contain("Register-ArgumentCompleter -Native -CommandName osync");
        PowerShellCompletion.Script.Should().NotMatchRegex(@"\$args\s*(\+)?=");
        PowerShellCompletion.Script.Should().Contain("OsyncCompletionCache");
        PowerShellCompletion.Script.All(c => c < 128).Should().BeTrue("Windows PowerShell 5.1 reads a BOM-less profile as ANSI");
    }

    [Fact]
    public void ProfileFiles_CoverBothEditionsAndScopesOnWindows()
    {
        var files = PowerShellCompletion.ProfileFiles(true, @"C:\Users\u\Documents", @"C:\Users\u");
        files.Should().HaveCount(4);
        files.Select(f => Path.GetFileName(f.Path)).Should().BeEquivalentTo(
            new[] { "Microsoft.PowerShell_profile.ps1", "profile.ps1", "Microsoft.PowerShell_profile.ps1", "profile.ps1" });
        files.Select(f => f.Edition).Distinct().Should().BeEquivalentTo(new[] { "PowerShell", "Windows PowerShell" });
        files.Count(f => f.CurrentHost).Should().Be(2);
        PowerShellCompletion.ProfileFiles(false, "/home/u/Documents", "/home/u").Should().HaveCount(2);
    }

    [Fact]
    public void ReadWriteProfile_KeepsEncoding()
    {
        var dir = Path.Combine(Path.GetTempPath(), "osync-ps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // ANSI (Windows-1252 'é' = 0xE9) is not valid UTF-8: the byte must survive
            var ansi = Path.Combine(dir, "ansi.ps1");
            File.WriteAllBytes(ansi, new byte[] { (byte)'#', (byte)' ', 0xE9, (byte)'\n' });
            var (text, enc) = PowerShellCompletion.ReadProfile(ansi);
            PowerShellCompletion.WriteProfile(ansi, PowerShellCompletion.Install(text, out _), enc);
            File.ReadAllBytes(ansi).Take(4).Should().Equal((byte)'#', (byte)' ', 0xE9, (byte)'\n');

            // UTF-8 with BOM keeps its BOM
            var bom = Path.Combine(dir, "bom.ps1");
            File.WriteAllText(bom, "# caf\u00e9\n", new UTF8Encoding(true));
            (text, enc) = PowerShellCompletion.ReadProfile(bom);
            text.Should().Be("# caf\u00e9\n");
            PowerShellCompletion.WriteProfile(bom, PowerShellCompletion.Install(text, out _), enc);
            File.ReadAllBytes(bom).Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
        }
        finally { Directory.Delete(dir, true); }
    }
}
