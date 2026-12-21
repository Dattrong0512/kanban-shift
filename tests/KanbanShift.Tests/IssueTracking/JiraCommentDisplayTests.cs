using System.Text.Json;
using KanbanShift.Modules.IssueTracking;

namespace KanbanShift.Tests;

public sealed class JiraCommentDisplayTests
{
    [Fact]
    public void ParseComments_keeps_plain_text_for_requirements_and_formats_display_only_when_requested()
    {
        const string json = """
            {
              "total": 1,
              "isLast": true,
              "comments": [
                {
                  "id": "101",
                  "author": { "displayName": "Fake Author", "accountId": "fake-acct-1" },
                  "created": "2026-01-01T00:00:00.000+0000",
                  "body": {
                    "type": "doc",
                    "version": 1,
                    "content": [
                      {
                        "type": "paragraph",
                        "content": [
                          { "type": "text", "text": "[REQ] Line 1" },
                          { "type": "hardBreak" },
                          {
                            "type": "text",
                            "text": "Safe docs",
                            "marks": [{ "type": "link", "attrs": { "href": "https://example.test/docs(v1)/spec" } }]
                          },
                          { "type": "text", "text": " " },
                          {
                            "type": "text",
                            "text": "Bad link",
                            "marks": [{ "type": "link", "attrs": { "href": "javascript:alert(1)" } }]
                          }
                        ]
                      },
                      {
                        "type": "codeBlock",
                        "attrs": { "language": "json" },
                        "content": [
                          { "type": "text", "text": "{\"ok\":true}" }
                        ]
                      },
                      {
                        "type": "mediaSingle",
                        "content": [
                          {
                            "type": "media",
                            "attrs": {
                              "type": "external",
                              "alt": "fake screenshot",
                              "url": "https://cdn.example.test/img(1).png"
                            }
                          }
                        ]
                      },
                      {
                        "type": "mediaSingle",
                        "content": [
                          {
                            "type": "media",
                            "attrs": {
                              "type": "file",
                              "id": "00000000-0000-0000-0000-000000000001",
                              "alt": "fake-attachment.png"
                            }
                          }
                        ]
                      }
                    ]
                  }
                }
              ]
            }
            """;

        using var doc = JsonDocument.Parse(json);

        var plain = JiraJson.ParseComments(doc.RootElement, 0);
        var plainBody = Assert.Single(plain.Comments).Body;
        Assert.StartsWith("[REQ] Line 1", plainBody, StringComparison.Ordinal);
        Assert.DoesNotContain("```json", plainBody, StringComparison.Ordinal);
        Assert.DoesNotContain("![fake screenshot]", plainBody, StringComparison.Ordinal);
        Assert.DoesNotContain("[attachment:", plainBody, StringComparison.Ordinal);
        Assert.DoesNotContain("](https://", plainBody, StringComparison.Ordinal);

        var display = JiraJson.ParseComments(doc.RootElement, 0, formatForDisplay: true);
        var displayBody = Assert.Single(display.Comments).Body;
        Assert.Contains("[REQ] Line 1\n[Safe docs](https://example.test/docs%28v1%29/spec)", displayBody, StringComparison.Ordinal);
        Assert.Contains("Bad link", displayBody, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", displayBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("```json\n{\"ok\":true}\n```", displayBody, StringComparison.Ordinal);
        Assert.Contains("![fake screenshot](https://cdn.example.test/img%281%29.png)", displayBody, StringComparison.Ordinal);
        Assert.Contains("[attachment: fake-attachment.png]", displayBody, StringComparison.Ordinal);
        Assert.DoesNotContain("00000000-0000-0000-0000-000000000001", displayBody, StringComparison.Ordinal);
    }
}
