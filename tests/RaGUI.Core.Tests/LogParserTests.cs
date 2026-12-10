using System.IO;
using System.Linq;
using System.Text;
using RaGUI.Core.Run;
using Xunit;

namespace RaGUI.Core.Tests;

public class LogParserTests
{
    private static string[] Lines(string lang, string file) =>
        File.ReadAllLines(Path.Combine("Fixtures", lang, file), Encoding.Unicode);

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public void Dry_run_mirror_log_is_parsed_the_same_in_any_language(string lang)
    {
        var entries = Lines(lang, "dryrun-mir.log").Select(LogParser.Parse).ToList();
        var files = entries.Where(e => e.Kind == LogEntryKind.File).ToList();
        var dirs = entries.Where(e => e.Kind == LogEntryKind.Directory).ToList();

        Assert.Equal(8, files.Count);
        Assert.Equal(2, files.Count(f => f.IsExtra));
        Assert.Equal(5002, files.Single(f => f.Path.EndsWith("in-new-dir.bin")).Size);
        Assert.Equal(13, files.Where(f => f.IsExtra).Sum(f => f.Size));

        Assert.Equal(6, dirs.Count);
        Assert.Equal(2, dirs.Count(d => d.IsExtra));
        Assert.All(dirs.Where(d => d.IsExtra), d => Assert.Equal(-1, d.Size));
        Assert.Equal(3, dirs.First().Size);
        Assert.All(dirs, d => Assert.EndsWith("\\", d.Path));
    }

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public void Error_lines_give_code_and_path(string lang)
    {
        var entries = Lines(lang, "real-error.log").Select(LogParser.Parse).ToList();
        var err = Assert.Single(entries, e => e.Kind == LogEntryKind.Error);
        Assert.Equal(32, err.ErrorCode);
        Assert.Equal(@"C:\T\fx\src\locked.txt", err.Path);
    }

    [Fact]
    public void Summary_and_blank_lines_are_ignored()
    {
        Assert.Equal(LogEntryKind.Other, LogParser.Parse("").Kind);
        Assert.Equal(LogEntryKind.Other, LogParser.Parse("    Bytes:      5054      5048         6         0         0        13").Kind);
        Assert.Equal(LogEntryKind.Other, LogParser.Parse("------------------------------------------------------------------------------").Kind);
    }

    [Fact]
    public void Unicode_and_unc_paths()
    {
        var e = LogParser.Parse("\t    New File\t\t  1610612736\t\\\\server\\share\\Ümlaut ñ 日本.txt");
        Assert.Equal(LogEntryKind.File, e.Kind);
        Assert.Equal(1610612736, e.Size);
        Assert.Equal(@"\\server\share\Ümlaut ñ 日本.txt", e.Path);
    }

    [Fact]
    public void Tailer_handles_split_writes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ragui-tail-{System.Guid.NewGuid():N}.log");
        try
        {
            var tail = new LogTailer(path);
            var got = new System.Collections.Generic.List<string>();
            var all = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("first line\r\nsecond ü line\r\nthi")).ToArray();
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.Write(all, 0, 7); // odd byte count: splits a UTF-16 char
                fs.Flush();
                tail.Poll(got.Add);
                fs.Write(all, 7, all.Length - 7);
                fs.Flush();
                tail.Poll(got.Add);
            }
            Assert.Equal(new[] { "first line", "second ü line" }, got);
            tail.Poll(got.Add, final: true);
            Assert.Equal("thi", got.Last());
        }
        finally { File.Delete(path); }
    }
}
