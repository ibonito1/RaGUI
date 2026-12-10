using System.Linq;
using RaGUI.Core.Robocopy;
using Xunit;

namespace RaGUI.Core.Tests;

public class CommandTests
{
    [Theory]
    [InlineData(@"C:\simple", @"C:\simple")]
    [InlineData(@"C:\with space", "\"C:\\with space\"")]
    [InlineData(@"C:\with space\", "\"C:\\with space\\\\\"")]
    [InlineData("", "\"\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    public void Quote_follows_windows_rules(string input, string expected) =>
        Assert.Equal(expected, CommandLine.Quote(input));

    [Theory]
    [InlineData(@"C:\with space\")]
    [InlineData(@"C:\")]
    [InlineData("a\"b")]
    [InlineData(@"\\server\share\dir with space")]
    [InlineData("/UNILOG:C:\\a b\\x.log")]
    public void Quote_then_split_round_trips(string arg)
    {
        var line = CommandLine.Join(new[] { "x", arg, "y" });
        Assert.Equal(new[] { "x", arg, "y" }, CommandLine.Split(line));
    }

    [Theory]
    [InlineData(@"C:\data\", @"C:\data")]
    [InlineData(@"C:\", @"C:\")]
    [InlineData(@"C:", @"C:\")]
    [InlineData(@"""D:\x y\""", @"D:\x y")]
    [InlineData(@"\\nas\share\", @"\\nas\share")]
    public void NormalizeDir(string input, string expected) =>
        Assert.Equal(expected, RoboCommand.NormalizeDir(input));

    [Fact]
    public void Builder_emits_catalog_order_and_values()
    {
        var cmd = new RoboCommand { Source = @"C:\src", Target = @"D:\dst\" };
        cmd.Options.Set("/MT", 16).Set("/J").SetList("/XF", new[] { "*.tmp", "Thumbs.db" });
        var args = CommandBuilder.BuildArgs(cmd);
        Assert.Equal(@"C:\src", args[0]);
        Assert.Equal(@"D:\dst", args[1]);
        Assert.Contains("/MT:16", args);
        Assert.Contains("/COPY:DAT", args);
        int xf = args.IndexOf("/XF");
        Assert.Equal("*.tmp", args[xf + 1]);
        Assert.Equal("Thumbs.db", args[xf + 2]);
    }

    [Fact]
    public void Exclusive_groups_clear_each_other()
    {
        var o = RoboOptions.SafeDefaults();
        Assert.True(o.IsSet("/E"));
        o.Set("/MIR");
        Assert.False(o.IsSet("/E"));
        o.Set("/COPYALL");
        Assert.False(o.IsSet("/COPY"));
        Assert.True(o.DeletesInTarget);
    }

    [Fact]
    public void Letters_are_normalized()
    {
        var o = new RoboOptions().Set("/COPY", "tad").Set("/IA", "hsq");
        Assert.Equal("DAT", o.Get("/COPY"));
        Assert.Equal("SH", o.Get("/IA"));
    }

    [Fact]
    public void Parse_round_trip()
    {
        var cmd = new RoboCommand { Source = @"C:\My Files", Target = @"\\nas\backup\My Files" };
        cmd.Files.Add("*.jpg");
        cmd.Options.Set("/MIR").Set("/MT", 32).Set("/DCOPY", "DAT").SetList("/XD", new[] { "node_modules", @"C:\My Files\tmp dir" });
        var line = CommandBuilder.BuildCommandLine(cmd);

        var parsed = CommandParser.Parse(line);
        Assert.Empty(parsed.Warnings);
        Assert.Equal(cmd.Source, parsed.Command.Source);
        Assert.Equal(cmd.Target, parsed.Command.Target);
        Assert.Equal(new[] { "*.jpg" }, parsed.Command.Files);
        Assert.Equal(CommandBuilder.BuildArgs(cmd), CommandBuilder.BuildArgs(parsed.Command));
    }

    [Fact]
    public void Parse_drops_engine_switches_and_keeps_unknown()
    {
        var r = CommandParser.Parse(@"robocopy.exe C:\a D:\b /E /LOG:x.log /NP /TEE /FOO /LFSM:10G /mt");
        Assert.Contains("/LOG:x.log", r.Ignored);
        Assert.Contains("/NP", r.Ignored);
        Assert.Contains("/FOO", r.Unknown);
        Assert.Contains("/LFSM:10G", r.Command.ExtraArgs);
        Assert.True(r.Command.Options.IsSet("/MT"));
        Assert.Equal(8, r.Command.Options.Threads);
        Assert.Contains("/MT", CommandBuilder.BuildArgs(r.Command));
    }

    [Theory]
    [InlineData(0, Outcome.Success, true)]
    [InlineData(1, Outcome.Success, true)]
    [InlineData(3, Outcome.Success, true)]
    [InlineData(4, Outcome.SuccessWithNotes, true)]
    [InlineData(7, Outcome.SuccessWithNotes, true)]
    [InlineData(8, Outcome.PartialFailure, false)]
    [InlineData(11, Outcome.PartialFailure, false)]
    [InlineData(16, Outcome.Fatal, false)]
    public void Exit_codes(int raw, Outcome outcome, bool success)
    {
        var e = new ExitCode(raw);
        Assert.Equal(outcome, e.Outcome);
        Assert.Equal(success, e.IsSuccess);
        Assert.NotEmpty(e.Explain());
    }

    [Fact]
    public void Capabilities_parse_help_switches()
    {
        var help = "  /MT[:n] :: threads\n     /A+:[RASHCNET] :: x\n          /COMPRESS :: y\n                /IM:: z\n /UNILOG:Datei :: w\n";
        var c = Capabilities.Parse(help);
        Assert.True(c.Supports("/MT"));
        Assert.True(c.Supports("/A+"));
        Assert.True(c.Supports("/COMPRESS"));
        Assert.True(c.Supports("/IM"));
        Assert.True(c.Supports("/UNILOG"));
        Assert.False(c.Supports("/SJ"));
    }

    [Fact]
    public void Every_catalog_switch_is_known_to_this_robocopy_or_marked_modern()
    {
        var caps = Capabilities.Detect();
        var missing = OptionCatalog.All.Where(o => !o.Modern && !caps.Supports(o.Switch)).Select(o => o.Switch).ToList();
        Assert.Empty(missing);
    }
}
