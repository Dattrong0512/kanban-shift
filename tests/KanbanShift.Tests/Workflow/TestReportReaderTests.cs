using System.Text;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Workflow.TestRuns;

namespace KanbanShift.Tests;

/// <summary>D34: the reports of real runs, and broken or hostile ones.</summary>
public sealed class TestReportReaderTests
{
    /// <summary>The reports come from Windows. Elsewhere their full paths get the form of this system.</summary>
    internal static string Fixture(string name)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TestReports", name));
        return TestOs.IsWindows ? text : Regex.Replace(text, @"C:((?:/|\\\\)[\w.-]+)+", m => m.Value[2..].Replace(@"\\", "/", StringComparison.Ordinal));
    }

    private static MemoryStream Stream(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Playwright_report_gives_status_assertion_location_attempts_and_attachments()
    {
        var tests = PlaywrightReportReader.Read(Stream(Fixture("playwright-1.66.json")));

        Assert.Equal(12, tests.Count);
        Assert.Equal((4, 4, 2, 2), (tests.Count(t => t.Status == "passed"), tests.Count(t => t.Status == "failed"), tests.Count(t => t.Status == "flaky"),
            tests.Count(t => t.Status == "skipped")));

        var total = tests.Single(t => t.Title == "shows total" && t.Project == "chromium");
        Assert.Equal(("failed", "checkout", 11, 1), (total.Status, total.Suite, total.Line, total.Retries));
        Assert.EndsWith("shop.spec.ts", total.File, StringComparison.Ordinal);
        Assert.Equal(("\"Cart\"", "\"Shop\""), (total.Expected, total.Actual));
        Assert.DoesNotContain('\x1B', total.Error!);
        Assert.Contains("@AC-02", total.Tags);
        Assert.Equal(["error-context", "screenshot", "trace", "video"], total.Attachments.Where(a => a.Attempt == 1).Select(a => a.Name).Order());

        // A test that passed only on the retry keeps the error of the first attempt.
        var flaky = tests.Single(t => t.Title == "sometimes" && t.Project == "chromium");
        Assert.Equal(("flaky", 1, "1", "0"), (flaky.Status, flaky.Retries, flaky.Expected, flaky.Actual));

        var pays = tests.First(t => t.Title.StartsWith("pays", StringComparison.Ordinal));
        Assert.Equal(["Press Pay"], pays.Steps);
        Assert.Null(pays.Error);

        // An object comparison has no "Expected:" line: both sides come from the diff.
        var adds = tests.Single(t => t.Title == "adds" && t.Project == "chromium");
        Assert.Contains("\"a\": 3", adds.Expected, StringComparison.Ordinal);
        Assert.DoesNotContain("\"a\": 2", adds.Expected, StringComparison.Ordinal);
        Assert.Contains("\"a\": 2", adds.Actual, StringComparison.Ordinal);
        Assert.Contains("unit log", adds.Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"suites": 5}""")]
    [InlineData("""{"suites": [{"specs": [{"title": "a", "tests": [{"status": "expected", "results": [""")]
    public void A_broken_playwright_report_is_refused_with_a_plain_message(string text)
    {
        var error = Assert.Throws<TestReportException>(() => PlaywrightReportReader.Read(Stream(text)));
        Assert.Contains("Playwright report", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Wrong_field_types_and_unknown_states_are_never_a_pass()
    {
        var tests = PlaywrightReportReader.Read(Stream("""
            {"config": {"rootDir": 5}, "suites": [7, null, {"title": 3, "specs": [
                {"title": 1, "file": [], "line": "x", "tags": [1, {}], "tests": [
                    {"status": "surprise", "results": [{"error": "text", "duration": "long", "attachments": [1, {"path": 5}, {"body": "%%"}]}]},
                    {"results": 3},
                    {"status": "unexpected", "results": []}
                ]}
            ]}]}
            """));
        Assert.Equal(["failed", "failed", "failed"], tests.Select(t => t.Status));
        Assert.All(tests, t => Assert.Empty(t.Attachments));
    }

    [Fact]
    public void JUnit_report_of_vitest_gives_diffs_locations_and_skipped_tests()
    {
        var tests = XmlReportReader.Read(Stream(Fixture("vitest-junit.xml")));

        Assert.Equal(["failed", "failed", "passed", "skipped"], tests.Select(t => t.Status));
        var adds = tests[0];
        Assert.Equal(("cart > adds @AC-02", "src/cart.test.ts", 3), (adds.Title, adds.File, adds.Line));
        Assert.Equal(("3", "2"), (adds.Expected, adds.Actual));
        Assert.Contains("unit log", adds.Log, StringComparison.Ordinal);
        Assert.Equal("{\n  \"a\": 3,\n  \"b\": 2,\n}", tests[1].Expected);
        Assert.Equal("{\n  \"a\": 2,\n  \"b\": 2,\n}", tests[1].Actual);
    }

    [Fact]
    public void JUnit_dialects_of_pytest_and_surefire_are_read()
    {
        var tests = XmlReportReader.Read(Stream("""
            <testsuites>
              <testsuite name="pytest">
                <testcase classname="tests.test_cart" name="test_total[2]" file="tests/test_cart.py" line="14" time="0.5">
                  <failure message="assert 2 == 3">tests/test_cart.py:15: AssertionError</failure></testcase>
                <testcase classname="tests.test_cart" name="test_boom"><error message="KeyError"/></testcase>
              </testsuite>
              <testsuite name="com.shop.CartTest">
                <testcase classname="com.shop.CartTest" name="total"><failure message="expected: &lt;3&gt; but was: &lt;2&gt;"/></testcase>
                <testcase classname="com.shop.CartTest" name="sometimes"><flakyFailure message="slow">stack</flakyFailure></testcase>
              </testsuite>
            </testsuites>
            """));
        Assert.Equal(["failed", "failed", "failed", "flaky"], tests.Select(t => t.Status));
        Assert.Equal((14, 500d), (tests[0].Line, tests[0].DurationMs));
        Assert.Equal(("3", "2"), (tests[2].Expected, tests[2].Actual));
    }

    [Fact]
    public void Trx_report_of_dotnet_test_gives_class_assertion_and_source_line()
    {
        var tests = XmlReportReader.Read(Stream(Fixture("dotnet-vstest.trx")));

        Assert.Equal((2, 3, 1), (tests.Count(t => t.Status == "passed"), tests.Count(t => t.Status == "failed"), tests.Count(t => t.Status == "skipped")));
        var adds = tests.Single(t => t.Title == "Adds");
        Assert.Equal(("A.Tests.CartTests", 4, "3", "2"), (adds.Suite, adds.Line, adds.Expected, adds.Actual));
        Assert.EndsWith("T.cs", adds.File, StringComparison.Ordinal);
        Assert.False(adds.IsFileKnown, "a passed test has no file, so it may not be part of the test's identity");
        Assert.Contains("log line", adds.Log, StringComparison.Ordinal);
        Assert.Contains(tests, t => t.Title == "Even(n: 1)" && t.Status == "failed");
        Assert.Contains(tests, t => t.Title == "Pays @AC-01" && t.Status == "passed");
    }

    [Theory]
    [InlineData("<!DOCTYPE t [<!ENTITY x SYSTEM \"file:///C:/Windows/win.ini\">]><testsuites><testcase name=\"&x;\"/></testsuites>")]
    [InlineData("<!DOCTYPE l [<!ENTITY a \"aaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]><testsuites><testcase name=\"&b;\"/></testsuites>")]
    [InlineData("<testsuites><testcase name=\"a\">")]
    [InlineData("<html><body>not a report</body></html>")]
    [InlineData("")]
    [InlineData("plain text")]
    public void Hostile_or_broken_xml_is_refused(string text) =>
        Assert.Throws<TestReportException>(() => XmlReportReader.Read(Stream(text)));

    [Fact]
    public void Deeply_nested_suites_are_refused_instead_of_filling_the_stack()
    {
        var xml = string.Concat(Enumerable.Repeat("<testsuite>", 5_000)) + "<testcase name=\"a\"/>" + string.Concat(Enumerable.Repeat("</testsuite>", 5_000));
        Assert.Throws<TestReportException>(() => XmlReportReader.Read(Stream(xml)));

        var json = """{"suites":[""" + string.Concat(Enumerable.Repeat("""{"suites":[""", 5_000));
        Assert.Throws<TestReportException>(() => PlaywrightReportReader.Read(Stream(json)));
    }
}
