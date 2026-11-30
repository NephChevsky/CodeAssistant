using System.Text;
using CodeAssistant.Lib.Models;

namespace CodeAssistant.Lib.Rendering
{
    /// <summary>Renders a plan as markdown. Phases and tasks are not included: they are read from the plan JSON.</summary>
    public static class FeaturePlanMarkdownRenderer
    {
        public static string Render(FeaturePlan plan)
        {
            StringBuilder md = new();
            md.AppendLine($"# Plan: {plan.Title}").AppendLine();
            if (!string.IsNullOrWhiteSpace(plan.RepositoryRoot))
            {
                md.AppendLine($"Repository: `{plan.RepositoryRoot}`").AppendLine();
            }

            md.AppendLine("## TL;DR").AppendLine().AppendLine(plan.Summary).AppendLine();

            AppendList(md, "Findings", plan.Findings);

            md.AppendLine("## Acceptance criteria").AppendLine();
            foreach (AcceptanceCriterion criterion in plan.AcceptanceCriteria)
            {
                md.AppendLine($"### {criterion.Id}").AppendLine().AppendLine(criterion.Description).AppendLine();
                md.AppendLine("| Test | Kind | Description | How to run | Expected result |");
                md.AppendLine("|------|------|-------------|------------|-----------------|");
                foreach (AcceptanceTest test in criterion.Tests)
                {
                    md.AppendLine($"| {Cell(test.Id)} | {test.Kind} | {Cell(test.Description)} | {Cell(test.HowToRun)} | {Cell(test.ExpectedResult)} |");
                }

                md.AppendLine();
            }

            if (plan.RelevantFiles.Count > 0)
            {
                md.AppendLine("## Relevant files").AppendLine();
                foreach (RelevantFile file in plan.RelevantFiles)
                {
                    md.AppendLine($"- `{file.Path}` ({file.Change.ToString().ToLowerInvariant()}) — {file.Purpose}");
                }

                md.AppendLine();
            }

            AppendList(md, "Decisions", plan.Decisions);
            AppendList(md, "Out of scope", plan.OutOfScope);
            AppendList(md, "Further considerations", plan.FurtherConsiderations, numbered: true);

            return md.ToString().TrimEnd() + Environment.NewLine;
        }

        private static void AppendList(StringBuilder md, string title, List<string> items, bool numbered = false)
        {
            if (items.Count == 0)
            {
                return;
            }

            md.AppendLine($"## {title}").AppendLine();
            for (int i = 0; i < items.Count; i++)
            {
                md.AppendLine(numbered ? $"{i + 1}. {items[i]}" : $"- {items[i]}");
            }

            md.AppendLine();
        }

        private static string Cell(string value)
        {
            return value.Replace("|", "\\|").Replace("\r\n", "<br>").Replace("\n", "<br>");
        }
    }
}
