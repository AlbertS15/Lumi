using System;
using System.IO;
using Xunit;
using Lumi.Rag;

namespace Lumi.Tests;

public sealed class AnswerActionsTests
{
    [Fact]
    public void LoadsRoleOverridesAndFallsBackWhenSelectionIsRemoved()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            var settings = new Settings { RolePresetId = "PROOFREAD" };
            settings.RolePresets.Add(new("proofread", "Proofread", "Keep the tone."));
            settings.RolePresets.Add(new(" CONCISE ", "One sentence", "Use one sentence."));
            settings.RolePresets.Add(new("invalid", "Invalid", " "));
            settings.SaveTo(path);
            var loaded = Settings.Load(path, Path.Combine(dir.FullName, "old.json"));

            Assert.Equal("Keep the tone.", loaded.SelectedRole().Instruction);
            var roles = loaded.AvailableRoles();
            Assert.Equal(6, roles.Count);
            Assert.Contains(roles, role => role.Name == "One sentence" && role.Instruction == "Use one sentence.");
            loaded.RolePresets.Clear();
            Assert.Equal(RolePreset.DefaultId, loaded.SelectedRole().Id);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void LoadsBuiltInOverrideAndCustomRoleFromHandEditedJson()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(path, """
                {
                  "RolePresetId": "CODE-REVIEW",
                  "RolePresets": [
                    { "Id": "code-review", "Name": "Security review", "Instruction": "Check insecure defaults." },
                    { "Id": "release-notes", "Name": "Release notes", "Instruction": "Summarize user-visible changes." }
                  ]
                }
                """);
            var settings = Settings.Load(path, Path.Combine(dir.FullName, "old.json"));

            Assert.Equal(new RolePreset("code-review", "Security review", "Check insecure defaults."), settings.SelectedRole());
            Assert.Single(settings.AvailableRoles(), role => role.Id == "code-review");
            settings.RolePresetId = "release-notes";
            Assert.Equal("Summarize user-visible changes.", settings.SelectedRole().Instruction);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void MarkdownFencesPromptAndContextButKeepsTheAnswerAsMarkdown()
    {
        var context = new AnswerContext("Test\n```\ncode", "API (test-model)", new("review", "Review", "Find bugs."));
        var markdown = context.ToMarkdown("**Finding**", complete: false, new[] { new RagHit(new RagChunk("/files/notes.md", 2, 4, "excerpt"), 1) });

        Assert.Contains("\n````\nTest\n```\ncode\n````\n", markdown, StringComparison.Ordinal);
        Assert.Contains("Model: API (test-model)\nRole: Review", markdown, StringComparison.Ordinal);
        Assert.Contains("Find bugs.", markdown, StringComparison.Ordinal);
        Assert.StartsWith("# Lumi\n\n## Prompt\n\n", markdown, StringComparison.Ordinal);
        Assert.Contains("## Context\n\n", markdown, StringComparison.Ordinal);
        Assert.Contains("### Sources\n\n- \\[/files/notes.md:2-4\\]\n\n", markdown, StringComparison.Ordinal);
        Assert.EndsWith("## Answer (partial)\n\n**Finding**\n", markdown, StringComparison.Ordinal);
        Assert.Contains("## Answer\n\n", context.ToMarkdown("done", true, Array.Empty<RagHit>()), StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultRolePreservesProviderInstruction()
    {
        Assert.Equal("provider baseline", RolePreset.AppendInstruction("provider baseline", " "));
        Assert.Equal("provider baseline\n\nActive role instruction:\nTranslate to Polish.",
            RolePreset.AppendInstruction("provider baseline", "Translate to Polish."));
    }
}
