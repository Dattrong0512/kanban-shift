using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>Reads JUnit XML and TRX. DTDs and external files are off, and size and depth are limited (hostile or broken reports).</summary>
internal static partial class XmlReportReader
{
    private const long MaxCharacters = 64L * 1024 * 1024;
    private const int MaxDepth = 60;

    public static List<ParsedTest> Read(Stream report)
    {
        try
        {
            using var reader = XmlReader.Create(report, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxCharacters,
                MaxCharactersFromEntities = 1024,
                // Runners write control characters of a test's own output into the file.
                CheckCharacters = false,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
            });
            reader.MoveToContent();
            return reader.LocalName switch
            {
                "TestRun" => ReadTrx(reader),
                "testsuites" or "testsuite" => ReadJUnit(reader),
                _ => throw new TestReportException("The report file is neither JUnit XML nor TRX."),
            };
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new TestReportException("The report file is broken, so its tests are not shown.", ex);
        }
    }

    private static List<ParsedTest> ReadJUnit(XmlReader reader)
    {
        var tests = new List<ParsedTest>();
        var suites = new Stack<(int Depth, string? Name, string? File)>();
        while (!reader.EOF)
        {
            if (reader.Depth > MaxDepth)
            {
                throw new TestReportException("The report file is nested too deeply.");
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "testsuite")
            {
                while (suites.Count > 0 && suites.Peek().Depth >= reader.Depth)
                {
                    suites.Pop();
                }

                suites.Push((reader.Depth, reader.GetAttribute("name"), reader.GetAttribute("file")));
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "testcase")
            {
                while (suites.Count > 0 && suites.Peek().Depth >= reader.Depth)
                {
                    suites.Pop();
                }

                var suite = suites.Count > 0 ? suites.Peek() : default;
                // Moves past the element by itself.
                tests.Add(ReadJUnitCase((XElement)XNode.ReadFrom(reader), suite.Name, suite.File));
                continue;
            }

            reader.Read();
        }

        return tests;
    }

    private static ParsedTest ReadJUnitCase(XElement element, string? suiteName, string? suiteFile)
    {
        var failure = Child(element, "failure") ?? Child(element, "error");
        var isSkipped = Child(element, "skipped") is not null || (string?)element.Attribute("status") is "skipped" or "notrun" or "disabled";
        // Maven Surefire: a rerun that passed.
        var flaky = Child(element, "flakyFailure") ?? Child(element, "flakyError");
        var shown = failure ?? flaky;
        var message = "";
        if (shown is not null)
        {
            var summary = AssertionText.Clean((string?)shown.Attribute("message"));
            var body = AssertionText.Clean(shown.Value);
            message = body.Contains(summary, StringComparison.Ordinal) ? body : (summary + "\n" + body).Trim('\n');
        }

        var (expected, actual) = AssertionText.Read(message);
        var name = (string?)element.Attribute("name") ?? "(no name)";
        var className = (string?)element.Attribute("classname");
        var file = (string?)element.Attribute("file") ?? suiteFile ?? (className is not null && SourceFile().IsMatch(className) ? className : null);
        return new ParsedTest(name, failure is not null ? ParsedTest.Failed : flaky is not null ? ParsedTest.Flaky : isSkipped ? ParsedTest.Skipped : ParsedTest.Passed)
        {
            Suite = string.IsNullOrWhiteSpace(className) ? suiteName : className,
            File = file,
            IsFileKnown = file is not null,
            Line = int.TryParse((string?)element.Attribute("line"), NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line > 0
                ? line
                : LineIn(message, file),
            DurationMs = double.TryParse((string?)element.Attribute("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && seconds is > 0 and < 1e7 ? seconds * 1000 : 0,
            Retries = flaky is null ? 0 : 1,
            Expected = expected,
            Actual = actual,
            Error = message.Length == 0 ? null : message,
            Log = shown is null ? null : Join(Child(element, "system-out")?.Value, Child(element, "system-err")?.Value),
        };
    }

    /// <summary>Runners without a line attribute print "src/cart.test.ts:3:68" in the message.</summary>
    private static int? LineIn(string message, string? file)
    {
        var start = file is null ? -1 : message.IndexOf(file + ":", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        var digits = new string([.. message.AsSpan(start + file!.Length + 1).ToString().TakeWhile(char.IsAsciiDigit).Take(7)]);
        return digits.Length > 0 ? int.Parse(digits, CultureInfo.InvariantCulture) : null;
    }

    private static List<ParsedTest> ReadTrx(XmlReader reader)
    {
        var results = new List<(string? TestId, ParsedTest Test)>();
        var definitions = new Dictionary<string, (string? ClassName, List<string> Tags)>(StringComparer.OrdinalIgnoreCase);
        while (!reader.EOF)
        {
            if (reader.Depth > MaxDepth)
            {
                throw new TestReportException("The report file is nested too deeply.");
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "UnitTestResult")
            {
                var element = (XElement)XNode.ReadFrom(reader);
                results.Add(((string?)element.Attribute("testId"), ReadTrxResult(element)));
                continue;
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "UnitTest")
            {
                var element = (XElement)XNode.ReadFrom(reader);
                if ((string?)element.Attribute("id") is { } id)
                {
                    definitions[id] = ((string?)Child(element, "TestMethod")?.Attribute("className"),
                        [.. element.Descendants().Where(e => e.Name.LocalName == "TestCategoryItem").Select(e => (string?)e.Attribute("TestCategory")).OfType<string>()]);
                }

                continue;
            }

            reader.Read();
        }

        return [.. results.Select(r => r.TestId is not null && definitions.TryGetValue(r.TestId, out var d)
            ? r.Test with { Suite = d.ClassName, Title = WithoutClass(r.Test.Title, d.ClassName), Tags = [.. d.Tags.Select(t => "@" + t.TrimStart('@'))] }
            : r.Test)];
    }

    private static ParsedTest ReadTrxResult(XElement element)
    {
        var output = Child(element, "Output");
        var error = output is null ? null : Child(output, "ErrorInfo");
        var message = AssertionText.Clean(error is null ? null : Child(error, "Message")?.Value);
        var stack = AssertionText.Clean(error is null ? null : Child(error, "StackTrace")?.Value);
        var status = (string?)element.Attribute("outcome") switch
        {
            "Passed" or "PassedButRunAborted" or "Warning" or "Completed" => ParsedTest.Passed,
            "NotExecuted" or "Inconclusive" or "NotRunnable" or "Pending" or "Disconnected" => ParsedTest.Skipped,
            _ => ParsedTest.Failed,
        };
        var isFailed = status == ParsedTest.Failed;
        var (expected, actual) = isFailed ? AssertionText.Read(message) : (null, null);
        // The first frame with a source line is where the assertion failed.
        var frame = isFailed ? Frame().Match(stack) : Match.Empty;
        return new ParsedTest((string?)element.Attribute("testName") ?? "(no name)", status)
        {
            File = frame.Success ? frame.Groups[1].Value : null,
            Line = frame.Success && int.TryParse(frame.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? line : null,
            DurationMs = TimeSpan.TryParse((string?)element.Attribute("duration"), CultureInfo.InvariantCulture, out var duration) && duration > TimeSpan.Zero
                ? duration.TotalMilliseconds
                : 0,
            Expected = expected,
            Actual = actual,
            Error = isFailed ? Join(message, stack) : null,
            Log = isFailed && output is not null ? Join(Child(output, "StdOut")?.Value, Child(output, "StdErr")?.Value) : null,
        };
    }

    private static string WithoutClass(string title, string? className) =>
        className is not null && title.Length > className.Length + 1 && title.StartsWith(className + ".", StringComparison.Ordinal)
            ? title[(className.Length + 1)..]
            : title;

    private static XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static string? Join(string? first, string? second)
    {
        var text = string.Join('\n', new[] { first?.Trim('\r', '\n'), second?.Trim('\r', '\n') }.Where(t => !string.IsNullOrWhiteSpace(t)));
        return text.Length == 0 ? null : text;
    }

    [GeneratedRegex(@" in ([^\n]+?):line (\d{1,7})")]
    private static partial Regex Frame();

    [GeneratedRegex(@"^[^\s:*?""<>|]+\.(?:[cm]?[jt]sx?|py|rb|php|go|rs|java|kt|cs)$", RegexOptions.IgnoreCase)]
    internal static partial Regex SourceFile();
}
