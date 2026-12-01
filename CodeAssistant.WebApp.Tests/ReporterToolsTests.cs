using CodeAssistant.Lib.Tools;
using Xunit;

namespace CodeAssistant.WebApp.Tests
{
    public sealed class ReporterToolsTests
    {
        [Fact]
        public void SubmitReport_Valid_RecordsNormalizedVerdict()
        {
            ReporterTools tools = new();

            string result = tools.SubmitReport(" Needs_Changes ", "# Report");

            Assert.Equal("Recorded. Stop here.", result);
            (string Verdict, string Report)? report = tools.TakeReport();
            Assert.Equal("needs_changes", report!.Value.Verdict);
            Assert.Equal("# Report", report.Value.Report);
        }

        [Fact]
        public void SubmitReport_InvalidVerdict_RecordsNothing()
        {
            ReporterTools tools = new();

            string result = tools.SubmitReport("approve", "# Report");

            Assert.StartsWith("Rejected.", result);
            Assert.Null(tools.TakeReport());
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void SubmitReport_EmptyReport_RecordsNothing(string report)
        {
            ReporterTools tools = new();

            string result = tools.SubmitReport("acceptable", report);

            Assert.StartsWith("Rejected.", result);
            Assert.Null(tools.TakeReport());
        }

        [Fact]
        public void TakeReport_ReturnsValueOnce()
        {
            ReporterTools tools = new();
            tools.SubmitReport("acceptable", "ok");

            Assert.NotNull(tools.TakeReport());
            Assert.Null(tools.TakeReport());
        }
    }
}
