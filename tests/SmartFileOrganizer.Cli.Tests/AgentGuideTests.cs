using System.CommandLine;
using System.Text.RegularExpressions;

namespace SmartFileOrganizer.Cli.Tests;

/// <summary>
/// The guide for a driving model (<c>docs/agent-guide.md</c>) and the skill file with the same text
/// (https://github.com/crack666/smart_file_organizer/issues/13). An agent follows it to the letter, so a command
/// that no longer exists would stop it.
/// </summary>
public class AgentGuideTests
{
    private static string Read(params string[] path) =>
        File.ReadAllText(Path.Combine([CliSchemaTests.RepoRoot(), .. path])).ReplaceLineEndings("\n");

    private static string Guide => Read("docs", "agent-guide.md");

    [Fact]
    public void TheSkill_HasAHeader_AndTheTextOfTheGuide()
    {
        var skill = Regex.Match(Read(".claude", "skills", "sfo-tidy-drive", "SKILL.md"), @"\A---\n(.*?)\n---\n\n(.*)\z", RegexOptions.Singleline);
        Assert.True(skill.Success, "SKILL.md has no header");
        Assert.Matches(@"\Aname: sfo-tidy-drive\ndescription: \S[^\n]*\z", skill.Groups[1].Value);
        Assert.Equal(Guide, skill.Groups[2].Value);
    }

    [Fact]
    public void EveryCommandLineOfTheGuide_IsUnderstoodBySfo()
    {
        var lines = Regex.Matches(Guide, @"```bash\n(.*?)```", RegexOptions.Singleline)
            .SelectMany(b => b.Groups[1].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries)).ToList();
        Assert.True(lines.Count > 25, $"only {lines.Count} command lines found");

        var root = SfoApp.BuildRoot(new CliHost { Out = TextWriter.Null, Error = TextWriter.Null }, new Commands.GlobalOptions());
        var refused = lines
            .Select(l => (Line: l, Errors: root.Parse(Regex.Replace(l, "^sfo ", string.Empty)
                .Replace("<job>", "1").Replace("<lib>", "2").Replace("<plan>", "3")).Errors))
            .Where(x => !x.Line.StartsWith("sfo ", StringComparison.Ordinal) || x.Errors.Count > 0)
            .Select(x => $"{x.Line}: {string.Join("; ", x.Errors.Select(e => e.Message))}").ToList();
        Assert.True(refused.Count == 0, string.Join("\n", refused));
    }
}
