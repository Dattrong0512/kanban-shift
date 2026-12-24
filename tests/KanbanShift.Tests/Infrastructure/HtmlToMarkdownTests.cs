using KanbanShift.Infrastructure.Text;

namespace KanbanShift.Tests;

public sealed class HtmlToMarkdownTests
{
    [Fact]
    public void Html_of_a_description_becomes_markdown()
    {
        const string html = """
            <p data-local-id="a1">As a <strong data-local-id="a2">buyer </strong>I want R&amp;D&nbsp;prices.<br>Second line<strong></strong></p>
            <h3>Acceptance Criteria</h3>
            <ul><li><p>First <em>item</em></p><ol><li>Nested</li><li>Other</li></ol></li>
              <li><p>See <a href="https://example.com/a?b=1&amp;c=2" class="x">the page</a></p></li></ul>
            <pre>if (a &lt; b) {
              run();
            }</pre><script>alert(1)</script>
            <table><tbody><tr><th><p>Code</p></th><th>Text</th></tr><tr><td>1</td><td><code>one</code></td></tr></tbody></table>
            """;

        Assert.Equal(
            """
            As a **buyer** I want R&D prices.
            Second line

            ### Acceptance Criteria

            - First *item*
               1. Nested
               2. Other
            - See [the page](https://example.com/a?b=1&c=2)

            ```
            if (a < b) {
              run();
            }
            ```

            | Code | Text |
            | --- | --- |
            | 1 | `one` |
            """.ReplaceLineEndings("\n"), HtmlToMarkdown.Convert(html));
    }

    [Theory]
    [InlineData("Plain text with a < b and List<string>")]
    [InlineData("- item\n\n<details>note</details>")]
    [InlineData("<T> is the type argument")]
    [InlineData("")]
    public void Other_text_stays_as_it_is(string text) => Assert.Equal(text, HtmlToMarkdown.Convert(text));

    [Fact]
    public void Links_only_go_to_the_web() =>
        Assert.Equal("click here", HtmlToMarkdown.Convert("<p><a href=\"javascript:alert(1)\">click</a> here</p>"));
}
